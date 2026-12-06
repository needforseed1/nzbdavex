using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Services;

namespace NzbWebDAV.Clients.Usenet.Connections;

/// <summary>
/// Thread-safe, lazy connection pool.
/// <para>
/// *  Connections are created through a user-supplied factory (sync or async).<br/>
/// *  At most <c>maxConnections</c> live instances exist at any time.<br/>
/// *  Idle connections older than <see cref="IdleTimeout"/> are disposed
///    automatically by a background sweeper.<br/>
/// *  <see cref="Dispose"/> / <see cref="DisposeAsync"/> stop the sweeper and
///    dispose all cached connections.  Borrowed handles returned afterwards are
///    destroyed immediately.
/// *  Note: This class was authored by ChatGPT 3o
/// </para>
/// </summary>
public sealed class ConnectionPool<T> : IDisposable, IAsyncDisposable
{
    private const int WarmValidationBatchSize = 4;
    private const int IdlePrewarmExpansionBatchSize = 16;
    private const int ConcurrentConnectionCreationLimit = 16;
    private static readonly TimeSpan DetachedCreationCompletionLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CreationCapacityRetryDelay = TimeSpan.FromMilliseconds(25);
    private const int DefaultRapidWarmValidationConcurrencyLimit = 32;
    private static readonly TimeSpan UnderfilledWarmRetryInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WarmFloorWarningDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultConnectionCapacityRecoveryInterval = TimeSpan.FromSeconds(10);

    /* -------------------------------- configuration -------------------------------- */

    public TimeSpan IdleTimeout { get; }
    public int LiveConnections => _live;
    public int IdleConnections => _idleConnections.Count;
    public int ActiveConnections => _live - _idleConnections.Count;
    public int WarmConnections => GetWarmConnectionCount();
    public int MaxConnections => _maxConnections;
    internal int EffectiveMaxConnections => Volatile.Read(ref _effectiveMaxConnections);
    internal int MinimumIdleConnections => _minimumIdleConnections;
    internal int MinimumWarmConnections => _minimumWarmConnections;
    public int AvailableConnections => Math.Max(0, _effectiveMaxConnections - ActiveConnections);
    public int LowPriorityConnectionLimit => _gate.GetAllowedCount(SemaphorePriority.Low);
    public int GetAvailableConnections(SemaphorePriority priority) =>
        _gate.GetAvailableCount(priority);
    public int PendingAcquisitions => Volatile.Read(ref _pendingAcquisitions);
    internal int InFlightCreations => Volatile.Read(ref _inFlightCreations);

    public event EventHandler<ConnectionPoolStats.ConnectionPoolChangedEventArgs>? OnConnectionPoolChanged;

    private readonly Func<CancellationToken, ValueTask<T>> _factory;
    private readonly Func<T, CancellationToken, ValueTask<bool>>? _validator;
    private readonly TimeSpan _validateAfterIdle;
    private readonly TimeSpan? _warmConnectionRefreshInterval;
    private readonly TimeSpan _warmMaintenanceRetryInterval;
    private readonly int _maxConnections;
    private readonly int _minimumIdleConnections;
    private readonly int _minimumWarmConnections;
    private readonly Func<Exception, bool>? _connectionCapacityRejected;
    private readonly Action<int, Exception>? _onConnectionCapacityReduced;
    private readonly TimeSpan _connectionCapacityRecoveryInterval;
    private readonly Action<int, int, bool>? _onWarmFloorStateChanged;
    private readonly ConnectionLifetimeBudget? _connectionBudget;
    private readonly WarmValidationCoordinator? _warmValidationCoordinator;
    private readonly bool _useRecoveryCapacity;
    private readonly Action<ConnectionPoolLifecycleEvent>? _onLifecycleEvent;

    /* --------------------------------- state --------------------------------------- */

    private readonly ConcurrentStack<Pooled> _idleConnections = new();
    private readonly object _idleLock = new();
    private readonly PrioritizedSemaphore _gate;
    private readonly SemaphoreSlim _creationGate;
    private readonly SemaphoreSlim _maintenanceGate = new(1, 1);
    private readonly CancellationTokenSource _sweepCts = new();
    private MaintenanceWorkGeneration _maintenanceWork = new();
    private readonly Task _sweeperTask; // keeps timer alive
    private TaskCompletionSource _operationsDrained = CompletedTaskSource();
    private readonly Queue<TaskCompletionSource> _idleWaiters = new();
    private TaskCompletionSource? _nextConnectionReturn;
    private readonly Dictionary<long, int> _prewarmSuspensions = [];

    private int _live; // number of connections currently alive
    private int _inFlightCreations;
    private long _nextDiagnosticCreationId;
    private int _pendingAcquisitions;
    private int _effectiveMaxConnections;
    private long _connectionCapacityChangedAt;
    private int _disposed; // 0 == false, 1 == true
    private int _activeOperations;
    private int _lastReportedWarmConnections;
    private int _prewarmingActivated;
    private long _nextPrewarmSuspensionId;
    private long _warmFloorBelowSince;
    private bool _warmFloorWarningRaised;

    /* ------------------------------------------------------------------------------ */

    public ConnectionPool(
        int maxConnections,
        Func<CancellationToken, ValueTask<T>> connectionFactory,
        TimeSpan? idleTimeout = null,
        Func<T, CancellationToken, ValueTask<bool>>? connectionValidator = null,
        TimeSpan? validateAfterIdle = null,
        int minimumIdleConnections = 0,
        int? minimumWarmConnections = null,
        TimeSpan? warmConnectionRefreshInterval = null,
        TimeSpan? warmMaintenanceRetryInterval = null,
        Func<Exception, bool>? connectionCapacityRejected = null,
        Action<int, Exception>? onConnectionCapacityReduced = null,
        TimeSpan? connectionCapacityRecoveryInterval = null,
        Action<int, int, bool>? onWarmFloorStateChanged = null,
        ConnectionLifetimeBudget? connectionBudget = null,
        WarmValidationCoordinator? warmValidationCoordinator = null,
        bool useRecoveryCapacity = false,
        int highPriorityReserve = 0,
        Action<ConnectionPoolLifecycleEvent>? onLifecycleEvent = null)
    {
        if (maxConnections <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxConnections));
        if (minimumIdleConnections < 0 || minimumIdleConnections > maxConnections)
            throw new ArgumentOutOfRangeException(nameof(minimumIdleConnections));
        var requestedMinimumWarmConnections =
            minimumWarmConnections ?? Math.Min(WarmValidationBatchSize, minimumIdleConnections);
        if (requestedMinimumWarmConnections < 0 ||
            requestedMinimumWarmConnections > minimumIdleConnections)
            throw new ArgumentOutOfRangeException(nameof(minimumWarmConnections));
        if (warmConnectionRefreshInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(warmConnectionRefreshInterval));
        if (warmMaintenanceRetryInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(warmMaintenanceRetryInterval));
        if (connectionCapacityRecoveryInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(connectionCapacityRecoveryInterval));
        if (highPriorityReserve < 0 || highPriorityReserve >= maxConnections)
            throw new ArgumentOutOfRangeException(nameof(highPriorityReserve));

        _factory = connectionFactory
                   ?? throw new ArgumentNullException(nameof(connectionFactory));
        IdleTimeout = idleTimeout ?? TimeSpan.FromMinutes(5);
        _validator = connectionValidator;
        _validateAfterIdle = validateAfterIdle ?? TimeSpan.FromSeconds(20);
        _minimumIdleConnections = minimumIdleConnections;
        _minimumWarmConnections = requestedMinimumWarmConnections;
        _warmConnectionRefreshInterval = warmConnectionRefreshInterval;
        _warmMaintenanceRetryInterval =
            warmMaintenanceRetryInterval ?? UnderfilledWarmRetryInterval;
        _connectionCapacityRejected = connectionCapacityRejected;
        _onConnectionCapacityReduced = onConnectionCapacityReduced;
        _connectionCapacityRecoveryInterval =
            connectionCapacityRecoveryInterval ?? DefaultConnectionCapacityRecoveryInterval;
        _onWarmFloorStateChanged = onWarmFloorStateChanged;
        _connectionBudget = connectionBudget;
        _warmValidationCoordinator = warmValidationCoordinator;
        _useRecoveryCapacity = useRecoveryCapacity;
        _onLifecycleEvent = onLifecycleEvent;

        _maxConnections = maxConnections;
        _effectiveMaxConnections = maxConnections;
        _gate = new PrioritizedSemaphore(
            maxConnections,
            maxConnections,
            highPriorityReserve: highPriorityReserve);
        _creationGate = new SemaphoreSlim(
            Math.Min(maxConnections, ConcurrentConnectionCreationLimit),
            Math.Min(maxConnections, ConcurrentConnectionCreationLimit));
        _sweeperTask = Task.Run(SweepLoop); // background idle-reaper
    }

    /* ============================== public API ==================================== */

    /// <summary>
    /// Borrow a connection. Low-priority callers are admitted only through the
    /// pool's non-reserved capacity while playback is active or waiting. Idle
    /// playback capacity is available to background work.
    /// </summary>
    public async Task<ConnectionLock<T>> GetConnectionLockAsync
    (
        SemaphorePriority priority,
        CancellationToken cancellationToken = default
    )
    {
        var permit = !BackgroundHealthBudget.IsPermitHeldByCaller && BackgroundHealthBudget.Current is { } budget
            ? await budget.AcquireAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            var connection = await GetConnectionLockAsync(
                priority, cancellationToken, false, false, false,
                trackPendingAcquisition: true).ConfigureAwait(false);
            if (permit is null) return connection;
            return new ConnectionLock<T>(connection.Connection,
                _ => { try { connection.Dispose(); } finally { permit.Dispose(); } },
                (_, reason) => { try { connection.Replace(reason); connection.Dispose(); } finally { permit.Dispose(); } });
        }
        catch
        {
            permit?.Dispose();
            throw;
        }
    }

    internal void UpdatePriorityOdds(SemaphorePriorityOdds priorityOdds) =>
        _gate.UpdatePriorityOdds(priorityOdds);

    private async Task<ConnectionLock<T>> GetConnectionLockCoreAsync
    (
        SemaphorePriority priority,
        CancellationToken cancellationToken,
        bool forceIdleValidation,
        bool oldestFirst,
        bool preserveIdleAge,
        WarmValidationCoordinator? validationCoordinator
    )
    {
        var lifecycleContext = CaptureLifecycleContext();
        // Make caller cancellation also cancel the wait on the gate.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _sweepCts.Token);

        TryRecoverConnectionCapacity();
        await _gate.WaitAsync(priority, linked.Token, UrgentRead.IsActive).ConfigureAwait(false);
        var returnGateOnFailure = true;

        try
        {
            // Pool might have been disposed after wait returned:
            if (Volatile.Read(ref _disposed) == 1)
            {
                ThrowDisposed();
            }

            T conn;
            var replaceDiscardedConnection = false;
            Task? replacementIdleTask = null;
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                // Try to reuse an existing idle connection.
                while (!replaceDiscardedConnection && TryTakeIdle(oldestFirst, out var item))
                {
                    // A borrowed idle socket is active while it is being validated.
                    // Publish that transition before awaiting provider I/O.
                    TriggerConnectionPoolChangedEvent();
                    var idleExpired = item.IsIdleExpired(IdleTimeout);
                    var preserveWarmFloor = idleExpired
                                            && _minimumIdleConnections > 0
                                            && _idleConnections.Count < _minimumIdleConnections;
                    if (idleExpired && !preserveWarmFloor)
                    {
                        replacementIdleTask = GetNextConnectionReturnTask();
                        DiscardConnection(item.Connection, "idle-expired", lifecycleContext);
                        if (!forceIdleValidation && TryTakeFreshIdle(oldestFirst, out var freshItem))
                        {
                            TriggerConnectionPoolChangedEvent();
                            returnGateOnFailure = false;
                            return BuildLock(
                                freshItem.Connection,
                                preserveIdleAge ? freshItem.LastUsedMillis : null);
                        }
                        replaceDiscardedConnection = true;
                        break;
                    }

                    if (_validator != null &&
                        (forceIdleValidation || preserveWarmFloor ||
                         item.IsValidationExpired(_validateAfterIdle)))
                    {
                        bool healthy;
                        try
                        {
                            using var validationLease = validationCoordinator is null
                                ? null
                                : await validationCoordinator.EnterAsync(linked.Token)
                                    .ConfigureAwait(false);
                            healthy = await _validator(item.Connection, linked.Token).ConfigureAwait(false);
                        }
                        catch (Exception exception)
                        {
                            DiscardConnection(item.Connection,
                                exception is OperationCanceledException ? "validation-cancelled" : "validation-failed",
                                lifecycleContext);
                            throw;
                        }

                        if (!healthy)
                        {
                            replacementIdleTask = GetNextConnectionReturnTask();
                            DiscardConnection(item.Connection, "validation-failed", lifecycleContext);
                            if (!forceIdleValidation && TryTakeFreshIdle(oldestFirst, out var freshItem))
                            {
                                TriggerConnectionPoolChangedEvent();
                                returnGateOnFailure = false;
                                return BuildLock(
                                    freshItem.Connection,
                                    preserveIdleAge ? freshItem.LastUsedMillis : null);
                            }
                            replaceDiscardedConnection = true;
                            break;
                        }
                    }

                    TriggerConnectionPoolChangedEvent();
                    returnGateOnFailure = false;
                    return BuildLock(
                        item.Connection,
                        preserveIdleAge ? item.LastUsedMillis : null);
                }

                // A returned socket and a free handshake slot are both valid ways
                // forward. Racing them prevents requests already queued for socket
                // creation from ignoring newly reusable connections.
                var ownsCreationSlot = replaceDiscardedConnection;
                if (replaceDiscardedConnection)
                    await _creationGate.WaitAsync(linked.Token).ConfigureAwait(false);
                else
                    ownsCreationSlot = await WaitForCreationSlotOrIdleAsync(linked.Token).ConfigureAwait(false);
                if (!ownsCreationSlot)
                {
                    replaceDiscardedConnection = false;
                    continue;
                }

                if (!replaceDiscardedConnection && !_idleConnections.IsEmpty)
                {
                    _creationGate.Release();
                    continue;
                }

                if (!TryReserveConnectionCreation())
                {
                    _creationGate.Release();
                    // Every connection slot is either live or already being
                    // established (including detached handshakes). Recursing here
                    // used to build an unbounded synchronous retry chain that
                    // could burn CPU and overflow the stack under sustained
                    // demand. Yield briefly instead; the next pass picks up a
                    // returned idle socket, a published detached connection, or
                    // capacity freed by a failed handshake.
                    await Task.Delay(CreationCapacityRetryDelay, linked.Token).ConfigureAwait(false);
                    replaceDiscardedConnection = false;
                    replacementIdleTask = null;
                    continue;
                }

                // Need a fresh connection.
                var creationReservationHeld = true;
                var creationGateTransferred = false;
                try
                {
                    try
                    {
                        var speculative = await CreateUnlessIdleReturnsAsync(
                            linked.Token,
                            priority,
                            replaceDiscardedConnection ? replacementIdleTask : null).ConfigureAwait(false);
                        creationGateTransferred = speculative.ReservationTransferred;
                        if (!speculative.Created)
                        {
                            if (!speculative.ReservationTransferred)
                                ReleaseConnectionCreationReservation();
                            creationReservationHeld = false;
                            replaceDiscardedConnection = false;
                            replacementIdleTask = null;
                            continue;
                        }

                        conn = speculative.Connection;
                        RegisterCreatedConnection();
                        creationReservationHeld = false;
                    }
                    finally
                    {
                        if (!creationGateTransferred) _creationGate.Release();
                    }
                }
                catch (Exception e)
                {
                    if (creationReservationHeld) ReleaseConnectionCreationReservation();
                    if (_connectionCapacityRejected?.Invoke(e) == true)
                        ReduceConnectionCapacity(e);
                    throw;
                }

                break;
            }

            if (Volatile.Read(ref _disposed) == 1)
            {
                DisposeConnection(conn);
                Interlocked.Decrement(ref _live);
                ReportLifecycle("removed", "pool-disposed", conn, lifecycleContext);
                ThrowDisposed();
            }

            RaiseEffectiveCapacityToLive();
            TriggerConnectionPoolChangedEvent();
            returnGateOnFailure = false;
            return BuildLock(conn);

            ConnectionLock<T> BuildLock(T c, long? preservedLastUsedMillis = null)
                => new(c,
                    returned => Return(returned, preservedLastUsedMillis, lifecycleContext, priority),
                    (discarded, reason) => Destroy(discarded, reason, lifecycleContext, priority));

            static void ThrowDisposed()
                => throw new ObjectDisposedException(nameof(ConnectionPool<T>));
        }
        finally
        {
            if (returnGateOnFailure) ReleaseGateIfOpen(priority);
        }
    }

    /* ========================== core helpers ====================================== */

    private readonly record struct Pooled(
        T Connection,
        long LastUsedMillis,
        long LastValidatedMillis)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsIdleExpired(TimeSpan idle, long nowMillis = 0)
        {
            if (nowMillis == 0) nowMillis = Environment.TickCount64;
            return unchecked(nowMillis - LastUsedMillis) >= idle.TotalMilliseconds;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsValidationExpired(TimeSpan idle, long nowMillis = 0)
        {
            if (nowMillis == 0) nowMillis = Environment.TickCount64;
            return unchecked(nowMillis - LastValidatedMillis) >= idle.TotalMilliseconds;
        }
    }

    private void Return(T connection, long? preservedLastUsedMillis, LifecycleContext lifecycleContext, SemaphorePriority priority)
    {
        var destroy = false;
        TaskCompletionSource? idleAvailableSignal = null;
        TaskCompletionSource? returnedSignal = null;
        lock (_idleLock)
        {
            if (Volatile.Read(ref _disposed) == 1)
                destroy = true;
            else
            {
                var now = Environment.TickCount64;
                _idleConnections.Push(new Pooled(
                    connection,
                    preservedLastUsedMillis ?? now,
                    now));
                _gate.Release(priority);
                idleAvailableSignal = TakeNextIdleWaiterUnsafe();
                returnedSignal = _nextConnectionReturn;
                _nextConnectionReturn = null;
            }
        }

        if (destroy)
        {
            Destroy(connection, "pool-disposed", lifecycleContext, priority);
            return;
        }

        WakeOneIdleWaiter(idleAvailableSignal);
        returnedSignal?.TrySetResult();
        TriggerConnectionPoolChangedEvent();
    }

    private void Destroy(T connection, string reason, LifecycleContext lifecycleContext, SemaphorePriority priority)
    {
        // When a lock requests replacement, we dispose the connection instead of reusing.
        DisposeConnection(connection);
        Interlocked.Decrement(ref _live);
        ReleaseGateIfOpen(priority);

        ReportLifecycle("removed", reason, connection, lifecycleContext);
        TriggerConnectionPoolChangedEvent();
    }

    private readonly record struct LifecycleContext(Guid? SessionId, Guid? RequestId);

    private LifecycleContext CaptureLifecycleContext()
    {
        if (_onLifecycleEvent is null) return default;
        var playback = PlaybackDiagnosticContext.Current;
        return new LifecycleContext(playback?.SessionId, playback?.RequestId);
    }

    private void ReportLifecycle(
        string eventName,
        string reason,
        T? connection,
        LifecycleContext context,
        double? elapsedMs = null,
        string? errorType = null,
        long? creationId = null)
    {
        if (_onLifecycleEvent is null) return;
        try
        {
            ConnectionPoolLifecycleEvent lifecycleEvent;
            lock (_idleLock)
            {
                var idle = _idleConnections.Count;
                lifecycleEvent = new ConnectionPoolLifecycleEvent(
                    eventName, reason, _live, idle, Math.Max(0, _live - idle),
                    _pendingAcquisitions, _inFlightCreations, _effectiveMaxConnections,
                    elapsedMs, context.SessionId, context.RequestId,
                    connection is null ? null : RuntimeHelpers.GetHashCode(connection), errorType, creationId);
            }
            // Never run external observers while holding the pool lock, and never
            // let diagnostics change socket ownership or cancellation behavior.
            _onLifecycleEvent(lifecycleEvent);
        }
        catch { /* Diagnostics are best effort. */ }
    }

    private void TriggerConnectionPoolChangedEvent()
    {
        int live;
        int idle;
        int warm;
        int effectiveMax;
        lock (_idleLock)
        {
            live = _live;
            idle = _idleConnections.Count;
            warm = GetWarmConnectionCountUnsafe(Environment.TickCount64, live, idle);
            effectiveMax = _effectiveMaxConnections;
        }
        Volatile.Write(ref _lastReportedWarmConnections, warm);
        OnConnectionPoolChanged?.Invoke(this, new ConnectionPoolStats.ConnectionPoolChangedEventArgs(
            live,
            idle,
            _maxConnections,
            _pendingAcquisitions,
            effectiveMax,
            warm
        ));
    }

    private int GetWarmConnectionCount()
    {
        lock (_idleLock)
        {
            var live = _live;
            var idle = _idleConnections.Count;
            return GetWarmConnectionCountUnsafe(Environment.TickCount64, live, idle);
        }
    }

    private int GetWarmConnectionCountUnsafe(long nowMillis, int live, int idle)
    {
        // Connections currently doing work are usable by definition. An idle
        // connection is warm only until it reaches the same age at which the
        // next borrower would have to validate it before use.
        var active = Math.Max(0, live - idle);
        var freshIdle = _idleConnections.Count(item =>
            !item.IsValidationExpired(_validateAfterIdle, nowMillis));
        return Math.Min(live, active + freshIdle);
    }

    private void ReduceConnectionCapacity(Exception exception)
    {
        int reducedTo;
        lock (_idleLock)
        {
            reducedTo = _live + _inFlightCreations;
            if (reducedTo >= _effectiveMaxConnections) return;
            if (reducedTo <= 0)
            {
                // A connection-capacity rejection (provider "too many
                // connections") is transient contention, not a permanent
                // outage. Never drive the pool to a terminal, self-disabling
                // state: floor capacity at 1 so the pool stays alive and
                // TryRecoverConnectionCapacity() can walk it back up to
                // _maxConnections once the provider accepts handshakes again.
                reducedTo = 1;
            }
            _effectiveMaxConnections = reducedTo;
            _connectionCapacityChangedAt = Stopwatch.GetTimestamp();
            _gate.UpdateMaxAllowed(reducedTo);
        }

        _onConnectionCapacityReduced?.Invoke(reducedTo, exception);
        TriggerConnectionPoolChangedEvent();
    }

    /// <summary>
    /// A provider's connection limit is usually per account and shared with
    /// other clients, so a rejection is not a permanent ceiling. Offer one more
    /// slot per recovery interval while demand exists; another rejection
    /// lowers the ceiling again. This costs at most one refused handshake per
    /// interval, which stays well clear of provider login-storm limits.
    /// </summary>
    private void TryRecoverConnectionCapacity()
    {
        if (Volatile.Read(ref _effectiveMaxConnections) >= _maxConnections) return;
        int recoveredTo;
        lock (_idleLock)
        {
            if (_effectiveMaxConnections >= _maxConnections) return;
            // Only probe a higher ceiling when the current one is actually in
            // use; an idle pool must not drift back to the full cap untested.
            if (_live + _inFlightCreations < _effectiveMaxConnections) return;
            if (Stopwatch.GetElapsedTime(_connectionCapacityChangedAt) < _connectionCapacityRecoveryInterval) return;
            recoveredTo = _effectiveMaxConnections + 1;
            _effectiveMaxConnections = recoveredTo;
            _connectionCapacityChangedAt = Stopwatch.GetTimestamp();
            _gate.UpdateMaxAllowed(recoveredTo);
        }

        TriggerConnectionPoolChangedEvent();
    }

    private bool TryReserveConnectionCreation()
    {
        lock (_idleLock)
        {
            if (Volatile.Read(ref _disposed) == 1) return false;
            if (_live + _inFlightCreations >= _effectiveMaxConnections) return false;
            _inFlightCreations++;
            return true;
        }
    }

    private void BeginOperation()
    {
        lock (_idleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed == 1, this);
            if (_activeOperations++ == 0)
                _operationsDrained = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void EndOperation()
    {
        TaskCompletionSource? drained = null;
        lock (_idleLock)
        {
            if (--_activeOperations == 0)
                drained = _operationsDrained;
        }

        drained?.TrySetResult();
    }

    private void BeginChildOperation()
    {
        lock (_idleLock)
        {
            // Child cleanup is registered while its parent acquisition is still
            // active, including when disposal has concurrently begun. This keeps
            // both operations on the same drain barrier without reopening a pool.
            if (_activeOperations <= 0)
                throw new InvalidOperationException(
                    "Cannot register a child operation without an active parent.");
            _activeOperations++;
        }
    }

    private static TaskCompletionSource CompletedTaskSource()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        completed.SetResult();
        return completed;
    }

    private static TaskCompletionSource NewSignalTaskSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task GetNextConnectionReturnTask()
    {
        lock (_idleLock)
            return (_nextConnectionReturn ??= NewSignalTaskSource()).Task;
    }

    private void RegisterCreatedConnection()
    {
        lock (_idleLock)
        {
            _inFlightCreations--;
            Interlocked.Increment(ref _live);
        }
    }

    private void ReleaseConnectionCreationReservation()
    {
        lock (_idleLock)
            _inFlightCreations--;
    }

    private async ValueTask<T> CreateConnectionAsync(
        CancellationToken cancellationToken,
        SemaphorePriority priority,
        ForegroundCreationAttempt attempt)
    {
        if (_connectionBudget is null)
        {
            attempt.Start(cancellationToken);
            return await InvokeFactoryAsync(cancellationToken, "foreground").ConfigureAwait(false);
        }

        using var reservation = await _connectionBudget
            .ReserveCreationAsync(_useRecoveryCapacity, priority, cancellationToken).ConfigureAwait(false);
        // An idle socket may have satisfied this request while it waited for
        // global admission. Do not begin an obsolete handshake after admission.
        attempt.Start(cancellationToken);
        var connection = await InvokeFactoryAsync(cancellationToken, "foreground").ConfigureAwait(false);
        reservation.Commit();
        return connection;
    }

    private sealed class ForegroundCreationAttempt
    {
        private int _state; // 0 queued, 1 factory committed, 2 queued work cancelled

        public bool TryCancelQueued() => Interlocked.CompareExchange(ref _state, 2, 0) == 0;

        public void Start(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
                throw new OperationCanceledException(cancellationToken);
        }
    }

    private async ValueTask<T> InvokeFactoryAsync(CancellationToken cancellationToken, string reason)
    {
        if (_onLifecycleEvent is null)
            return await _factory(cancellationToken).ConfigureAwait(false);

        var context = CaptureLifecycleContext();
        var creationId = Interlocked.Increment(ref _nextDiagnosticCreationId);
        ReportLifecycle("creation-started", reason, default, context, creationId: creationId);
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            var connection = await _factory(cancellationToken).ConfigureAwait(false);
            ReportLifecycle("creation-completed", reason, connection, context,
                Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, creationId: creationId);
            return connection;
        }
        catch (Exception exception)
        {
            ReportLifecycle(exception is OperationCanceledException ? "creation-cancelled" : "creation-failed",
                reason, default, context, Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                exception.GetType().Name, creationId);
            throw;
        }
    }

    private async ValueTask<(bool Created, T Connection)> TryCreatePrewarmedConnectionAsync(
        CancellationToken cancellationToken,
        bool demandPrewarm)
    {
        if (_connectionBudget is null)
            return (true, await InvokeFactoryAsync(cancellationToken, "prewarm").ConfigureAwait(false));

        ConnectionLifetimeBudget.CreationReservation reservation;
        while (!_connectionBudget.TryReserveCreation(
                   _useRecoveryCapacity,
                   allowWhileForegroundWaiting: demandPrewarm,
                   out reservation))
        {
            if (!demandPrewarm) return (false, default!);

            // An imminent queue/health burst is useful work, but it may use only
            // the budget's small speculative quota. Waiting here lets that quota
            // turn over while preserving the majority of handshake slots for
            // real ARTICLE/STAT acquisitions.
            await Task.Delay(CreationCapacityRetryDelay, cancellationToken)
                .ConfigureAwait(false);
        }

        using (reservation)
        {
            var connection = await InvokeFactoryAsync(cancellationToken, "prewarm").ConfigureAwait(false);
            reservation.Commit();
            return (true, connection);
        }
    }

    private async Task<(bool Created, T Connection, bool ReservationTransferred)>
        CreateUnlessIdleReturnsAsync(
            CancellationToken cancellationToken,
            SemaphorePriority priority,
            Task? replacementIdleTask)
    {
        var lifecycleContext = CaptureLifecycleContext();
        // The creation is governed by the pool's lifetime rather than only this
        // caller so an in-flight handshake can be detached below and finish as
        // published idle capacity. The caller still cancels it while attached.
        var creationGovernor = CancellationTokenSource.CreateLinkedTokenSource(
            _sweepCts.Token);
        var callerRegistration = cancellationToken.Register(
            static state => ((CancellationTokenSource)state!).Cancel(), creationGovernor);
        var governorTransferred = false;
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var attempt = new ForegroundCreationAttempt();
            var creationTask = CreateConnectionAsync(creationGovernor.Token, priority, attempt).AsTask();
            var idleTask = replacementIdleTask is null
                ? WaitForIdleAsync(idleCts.Token)
                : replacementIdleTask.WaitAsync(idleCts.Token);
            var completed = await Task.WhenAny(creationTask, idleTask).ConfigureAwait(false);

            if (completed == creationTask)
            {
                idleCts.Cancel();
                try
                {
                    await idleTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (idleCts.IsCancellationRequested)
                {
                }

                return (true, await creationTask.ConfigureAwait(false), false);
            }

            try
            {
                await idleTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // A factory can complete just after cancellation or ignore its
                // token briefly. Cancel creationGovernor explicitly here because
                // CancellationToken callbacks run LIFO (idleCts may have won the
                // race and disposed callerRegistration before its callback ran).
                callerRegistration.Dispose();
                creationGovernor.Cancel();
                governorTransferred = true;
                BeginChildOperation();
                _ = CompleteCancelledCreationAsync(creationTask, creationGovernor, lifecycleContext);
                return (false, default!, true);
            }
            // A reusable socket is the shortest path forward for this caller, but
            // the handshake already in flight is still useful capacity. Cancelling
            // it here pinned the pool at whatever size it had when a demand burst
            // began: fast idle returns won every race, so no new connection could
            // ever finish while work was queued. Instead, detach the creation from
            // this caller and publish the socket as idle capacity when it
            // completes. The creation reservation transfers to the detached task,
            // so growth stays bounded by the pool's effective maximum, the
            // per-pool creation gate, and the global handshake budget. Pool
            // disposal still drains the detached work through the child-operation
            // barrier.
            if (!creationTask.IsCompleted)
            {
                callerRegistration.Dispose();
                if (attempt.TryCancelQueued())
                {
                    // No handshake exists to preserve. Withdraw this waiter from
                    // the shared queue rather than making newer playback wait
                    // behind work already satisfied by the returned socket.
                    creationGovernor.Cancel();
                    try { await creationTask.ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    ReportLifecycle("creation-queue-cancelled", "idle-return", default, lifecycleContext);
                    return (false, default!, false);
                }
                creationGovernor.CancelAfter(DetachedCreationCompletionLimit);
                governorTransferred = true;
                BeginChildOperation();
                _ = CompleteDetachedCreationAsync(creationTask, creationGovernor, lifecycleContext);
                return (false, default!, true);
            }

            try
            {
                // The handshake may have won the race just after the idle signal.
                var connection = await creationTask.ConfigureAwait(false);
                return (true, connection, false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Re-enter the normal acquisition loop so the returned connection is
                // subject to the same expiry and health validation as any other idle
                // connection. Another waiter may win it first, which is harmless.
                return (false, default!, false);
            }
        }
        finally
        {
            if (!governorTransferred)
            {
                callerRegistration.Dispose();
                creationGovernor.Dispose();
            }
        }
    }

    private async Task CompleteDetachedCreationAsync(
        Task<T> creationTask,
        CancellationTokenSource creationGovernor,
        LifecycleContext lifecycleContext)
    {
        try
        {
            var connection = await creationTask.ConfigureAwait(false);
            // Publish only while the pool still has queued demand (or is below
            // its activated idle floor). A handshake that outlives the burst it
            // was started for must not hold shared lifetime-budget capacity that
            // other pools or backup recovery may be waiting on.
            if (HasDemandForDetachedConnection() && TryPublishPrewarmedConnection(connection))
            {
                RaiseEffectiveCapacityToLive();
                SignalIdleAvailable();
                TriggerConnectionPoolChangedEvent();
            }
            else
            {
                DisposeConnection(connection);
                ReleaseConnectionCreationReservation();
                ReportLifecycle("removed", Volatile.Read(ref _disposed) == 1
                    ? "pool-disposed" : "late-creation-unused", connection, lifecycleContext);
            }
        }
        catch (Exception e)
        {
            ReleaseConnectionCreationReservation();
            // A provider connection-limit response still carries useful capacity
            // information even though this detached connection never completed.
            if (e is not OperationCanceledException &&
                _connectionCapacityRejected?.Invoke(e) == true)
                ReduceConnectionCapacity(e);
        }
        finally
        {
            creationGovernor.Dispose();
            _creationGate.Release();
            EndOperation();
        }
    }

    private async Task CompleteCancelledCreationAsync(
        Task<T> creationTask, CancellationTokenSource creationGovernor,
        LifecycleContext lifecycleContext)
    {
        T? discardedConnection = default;
        var discarded = false;
        try
        {
            discardedConnection = await creationTask.ConfigureAwait(false);
            DisposeConnection(discardedConnection);
            discarded = true;
        }
        catch { /* Cancellation/factory failures are observed by this owner. */ }
        finally
        {
            ReleaseConnectionCreationReservation();
            if (discarded)
                ReportLifecycle("removed", "late-creation-cancelled", discardedConnection, lifecycleContext);
            creationGovernor.Dispose();
            _creationGate.Release();
            EndOperation();
        }
    }

    private bool HasDemandForDetachedConnection()
    {
        if (Volatile.Read(ref _pendingAcquisitions) > 0) return true;
        lock (_idleLock)
        {
            return Volatile.Read(ref _prewarmingActivated) == 1 &&
                   _idleConnections.Count < _minimumIdleConnections;
        }
    }

    private void RaiseEffectiveCapacityToLive()
    {
        lock (_idleLock)
        {
            if (_live <= _effectiveMaxConnections) return;
            _effectiveMaxConnections = Math.Min(_live, _maxConnections);
            _gate.UpdateMaxAllowed(_effectiveMaxConnections);
        }
    }

    private bool TryTakeFreshIdle(bool oldestFirst, out Pooled item)
    {
        if (_validateAfterIdle <= TimeSpan.Zero)
        {
            item = default;
            return false;
        }

        var now = Environment.TickCount64;
        lock (_idleLock)
        {
            if (_idleConnections.IsEmpty)
            {
                item = default;
                return false;
            }

            var popped = new List<Pooled>();
            var foundIndex = -1;
            while (_idleConnections.TryPop(out var candidate))
            {
                var isFresh = !candidate.IsIdleExpired(IdleTimeout, now) &&
                              !candidate.IsValidationExpired(_validateAfterIdle, now);
                if (isFresh)
                {
                    if (!oldestFirst)
                    {
                        // Restore skipped items in original LIFO order and return immediately.
                        for (var i = popped.Count - 1; i >= 0; i--)
                            _idleConnections.Push(popped[i]);
                        item = candidate;
                        return true;
                    }
                    if (foundIndex < 0 || candidate.LastValidatedMillis <= popped[foundIndex].LastValidatedMillis)
                        foundIndex = popped.Count;
                }
                popped.Add(candidate);
            }

            if (foundIndex < 0)
            {
                for (var i = popped.Count - 1; i >= 0; i--)
                    _idleConnections.Push(popped[i]);
                item = default;
                return false;
            }

            item = popped[foundIndex];
            for (var i = popped.Count - 1; i >= 0; i--)
            {
                if (i == foundIndex) continue;
                _idleConnections.Push(popped[i]);
            }
            return true;
        }
    }

    private bool TryTakeIdle(bool oldestFirst, out Pooled item)
    {
        lock (_idleLock)
        {
            if (!oldestFirst) return _idleConnections.TryPop(out item);
            if (!_idleConnections.TryPop(out item)) return false;

            var newer = new List<Pooled>();
            while (_idleConnections.TryPop(out var candidate))
            {
                // Items lower in the LIFO stack were returned earlier. Prefer
                // the lower item when timestamps share the same millisecond.
                if (candidate.LastValidatedMillis <= item.LastValidatedMillis)
                {
                    newer.Add(item);
                    item = candidate;
                }
                else
                    newer.Add(candidate);
            }

            // Restore the remaining sockets in their original LIFO order.
            for (var i = newer.Count - 1; i >= 0; i--)
                _idleConnections.Push(newer[i]);
            return true;
        }
    }

    private async Task<bool> WaitForCreationSlotOrIdleAsync(CancellationToken cancellationToken)
    {
        using var creationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var creationTask = _creationGate.WaitAsync(creationCts.Token);
        var idleTask = WaitForIdleAsync(idleCts.Token);
        var completed = await Task.WhenAny(creationTask, idleTask).ConfigureAwait(false);

        return await CompleteCreationSlotRaceAsync(
            _creationGate, creationCts, idleCts, creationTask, idleTask, completed).ConfigureAwait(false);
    }

    internal static async Task<bool> CompleteCreationSlotRaceAsync(
        SemaphoreSlim creationGate, CancellationTokenSource creationCts,
        CancellationTokenSource idleCts, Task creationTask, Task idleTask, Task completed)
    {
        if (completed == idleTask)
        {
            try
            {
                await idleTask.ConfigureAwait(false);
                return false;
            }
            finally
            {
                // Cancellation can win just as the other wait acquires a slot.
                // Observe that wait even when the winning task throws.
                creationCts.Cancel();
                try
                {
                    await creationTask.ConfigureAwait(false);
                    creationGate.Release();
                }
                catch (OperationCanceledException) when (creationCts.IsCancellationRequested)
                {
                }
            }
        }

        var ownsSlot = false;
        try
        {
            await creationTask.ConfigureAwait(false);
            ownsSlot = true;
        }
        finally
        {
            idleCts.Cancel();
            try
            {
                await idleTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (idleCts.IsCancellationRequested)
            {
            }
            catch
            {
                if (ownsSlot) creationGate.Release();
                throw;
            }
        }
        return true;
    }

    private async Task WaitForIdleAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource signal;
        lock (_idleLock)
        {
            if (!_idleConnections.IsEmpty) return;
            signal = NewSignalTaskSource();
            _idleWaiters.Enqueue(signal);
        }

        using var registration = cancellationToken.Register(
            () => signal.TrySetCanceled(cancellationToken));
        await signal.Task.ConfigureAwait(false);
    }

    private void SignalIdleAvailable()
    {
        WakeOneIdleWaiter();
    }

    private void WakeOneIdleWaiter(TaskCompletionSource? signal = null)
    {
        while (true)
        {
            if (signal is null)
            {
                lock (_idleLock)
                {
                    if (_idleConnections.IsEmpty) return;
                    signal = TakeNextIdleWaiterUnsafe();
                }
            }

            if (signal is null || signal.TrySetResult()) return;
            signal = null;
        }
    }

    private TaskCompletionSource? TakeNextIdleWaiterUnsafe()
    {
        while (_idleWaiters.TryDequeue(out var signal))
            if (!signal.Task.IsCompleted)
                return signal;
        return null;
    }

    private void CancelIdleWaiters()
    {
        List<TaskCompletionSource> waiters;
        lock (_idleLock)
        {
            waiters = [.. _idleWaiters];
            _idleWaiters.Clear();
        }

        foreach (var waiter in waiters)
            waiter.TrySetCanceled(_sweepCts.Token);
    }

    private void DiscardConnection(T connection, string reason, LifecycleContext lifecycleContext = default)
    {
        DisposeConnection(connection);
        Interlocked.Decrement(ref _live);
        ReportLifecycle("removed", reason, connection, lifecycleContext);
        TriggerConnectionPoolChangedEvent();
    }

    private void ReleaseGateIfOpen(SemaphorePriority priority)
    {
        lock (_idleLock)
        {
            if (Volatile.Read(ref _disposed) == 0)
                _gate.Release(priority);
        }
    }

    public void CloseIdleConnections()
    {
        _ = TrimIdleConnections(0);
    }

    /// <summary>
    /// Temporarily stops speculative warming and retains at most the requested
    /// number of idle sockets. Borrowed connections and real acquisitions are
    /// never interrupted. Disposing the returned scope re-enables warming.
    /// </summary>
    public IDisposable SuspendPrewarming(int retainedIdleConnections, out int closedConnections)
    {
        retainedIdleConnections = Math.Clamp(retainedIdleConnections, 0, _maxConnections);
        MaintenanceWorkGeneration? maintenanceToRetire = null;
        long suspensionId;
        lock (_idleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed == 1, this);
            suspensionId = ++_nextPrewarmSuspensionId;
            if (_prewarmSuspensions.Count == 0)
                maintenanceToRetire = _maintenanceWork;
            _prewarmSuspensions.Add(suspensionId, retainedIdleConnections);
        }

        // Stop prewarm/validation already in progress before trimming. A
        // factory that completes after cancellation cannot publish above the
        // retained floor because TryPublishPrewarmedConnection checks the scope.
        maintenanceToRetire?.Retire();
        closedConnections = TrimIdleConnections(retainedIdleConnections);
        return new PrewarmSuspension(this, suspensionId);
    }

    private void ResumePrewarming(long suspensionId)
    {
        lock (_idleLock)
        {
            if (!_prewarmSuspensions.Remove(suspensionId) || _prewarmSuspensions.Count != 0)
                return;
            if (Volatile.Read(ref _disposed) == 1) return;
            _maintenanceWork = new MaintenanceWorkGeneration();
        }
    }

    private bool TryAcquireMaintenanceLease(out MaintenanceWorkGeneration.Lease lease)
    {
        lock (_idleLock)
        {
            if (_prewarmSuspensions.Count > 0 || Volatile.Read(ref _disposed) == 1)
            {
                lease = null!;
                return false;
            }

            lease = _maintenanceWork.Acquire();
            return true;
        }
    }

    public int TrimIdleConnections(int retainedIdleConnections)
    {
        retainedIdleConnections = Math.Clamp(retainedIdleConnections, 0, _maxConnections);
        List<T> idle;
        lock (_idleLock)
        {
            var retained = new List<Pooled>(retainedIdleConnections);
            idle = new List<T>(Math.Max(0, _idleConnections.Count - retainedIdleConnections));
            while (_idleConnections.TryPop(out var item))
            {
                if (retained.Count < retainedIdleConnections)
                    retained.Add(item);
                else
                    idle.Add(item.Connection);
            }

            // Preserve the newest retained connection at the top of the stack.
            for (var i = retained.Count - 1; i >= 0; i--)
                _idleConnections.Push(retained[i]);
        }

        foreach (var connection in idle)
            DiscardConnection(connection, "idle-trim");

        return idle.Count;
    }

    public async Task PrewarmAsync(int count, CancellationToken cancellationToken = default)
        => await PrewarmAsync(count, demandPrewarm: false, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Prewarms for an imminent foreground workload. Unlike idle maintenance,
    /// this may keep using the shared budget's bounded speculative quota while
    /// unrelated foreground acquisitions are waiting.
    /// </summary>
    internal async Task PrewarmForDemandAsync(
        int count,
        CancellationToken cancellationToken = default)
        => await PrewarmAsync(count, demandPrewarm: true, cancellationToken)
            .ConfigureAwait(false);

    private async Task PrewarmAsync(
        int count,
        bool demandPrewarm,
        CancellationToken cancellationToken)
    {
        // Pools are deliberately cold when created unless their owner explicitly
        // activates the configured persistent floor. The first foreground prewarm
        // also activates idle maintenance for the lifetime of this pool.
        if (count > 0) Volatile.Write(ref _prewarmingActivated, 1);
        if (!TryAcquireMaintenanceLease(out var maintenanceLease)) return;
        using (maintenanceLease)
        {
            await PrewarmWithLeaseAsync(
                    count, demandPrewarm, cancellationToken, maintenanceLease.Token)
                .ConfigureAwait(false);
        }
    }

    public void ActivateIdlePrewarming()
    {
        if (_minimumIdleConnections > 0)
            Volatile.Write(ref _prewarmingActivated, 1);
    }

    private async Task PrewarmWithLeaseAsync(
        int count,
        bool demandPrewarm,
        CancellationToken cancellationToken,
        CancellationToken maintenanceToken)
    {
        BeginOperation();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _sweepCts.Token, maintenanceToken);
            await _maintenanceGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                var target = Math.Clamp(count, 0, _maxConnections);
                var connectionsNeeded = Math.Max(
                    0, target - LiveConnections - Volatile.Read(ref _inFlightCreations));
                if (connectionsNeeded == 0) return;

                var workerCount = Math.Min(
                    connectionsNeeded,
                    Math.Min(_maxConnections, ConcurrentConnectionCreationLimit));
                var workers = Enumerable.Range(0, workerCount)
                    .Select(_ => PrewarmWorkerAsync(target, demandPrewarm, linked.Token))
                    .ToArray();
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            finally
            {
                _maintenanceGate.Release();
            }
        }
        finally
        {
            EndOperation();
        }
    }

    public async Task RefreshWarmConnectionsAsync(CancellationToken cancellationToken = default)
    {
        if (_minimumIdleConnections == 0 || _validator == null) return;
        var count = Math.Min(
            _minimumWarmConnections,
            Volatile.Read(ref _effectiveMaxConnections));
        await RefreshWarmConnectionsAsync(count, cancellationToken).ConfigureAwait(false);
    }

    public async Task RefreshWarmConnectionsAsync(
        int count,
        CancellationToken cancellationToken = default)
    {
        await RefreshWarmConnectionsAsync(
            count, DefaultRapidWarmValidationConcurrencyLimit, cancellationToken).ConfigureAwait(false);
    }

    public async Task RefreshWarmConnectionsAsync(
        int count,
        int maxConcurrency,
        CancellationToken cancellationToken = default)
    {
        await TryRefreshWarmConnectionsAsync(
                count, maxConcurrency, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<bool> TryRefreshWarmConnectionsAsync(
        int count,
        int maxConcurrency,
        CancellationToken cancellationToken)
    {
        if (_minimumIdleConnections == 0 || _validator == null || count <= 0)
            return true;
        if (!TryAcquireMaintenanceLease(out var maintenanceLease)) return false;
        using (maintenanceLease)
        {
            await RefreshWarmConnectionsWithLeaseAsync(
                    count, maxConcurrency, null,
                    cancellationToken, maintenanceLease.Token,
                    _warmValidationCoordinator)
                .ConfigureAwait(false);
            return true;
        }
    }

    public async Task PrimeWarmConnectionsAsync(
        int count,
        int maxConcurrency,
        Func<T, CancellationToken, ValueTask> primer,
        CancellationToken cancellationToken = default)
    {
        await PrimeWarmConnectionsAsync(
                count, maxConcurrency, primer, cancellationToken,
                _warmValidationCoordinator)
            .ConfigureAwait(false);
    }

    internal async Task PrimeWarmConnectionsAsync(
        int count,
        int maxConcurrency,
        Func<T, CancellationToken, ValueTask> primer,
        CancellationToken cancellationToken,
        WarmValidationCoordinator? validationCoordinator)
    {
        ArgumentNullException.ThrowIfNull(primer);
        if (count <= 0) return;
        if (!TryAcquireMaintenanceLease(out var maintenanceLease)) return;
        using (maintenanceLease)
        {
            await RefreshWarmConnectionsWithLeaseAsync(
                    count, maxConcurrency, primer,
                    cancellationToken, maintenanceLease.Token,
                    validationCoordinator)
                .ConfigureAwait(false);
        }
    }

    private async Task RefreshWarmConnectionsWithLeaseAsync(
        int requestedCount,
        int maxConcurrency,
        Func<T, CancellationToken, ValueTask>? primer,
        CancellationToken cancellationToken,
        CancellationToken maintenanceToken,
        WarmValidationCoordinator? validationCoordinator)
    {
        BeginOperation();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _sweepCts.Token, maintenanceToken);
            await _maintenanceGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                // Keep maintenance cheap and staggered. Real borrowers still
                // validate any connection that exceeded validateAfterIdle.
                var count = Math.Min(requestedCount,
                    Math.Min(
                        Volatile.Read(ref _effectiveMaxConnections),
                        primer is null ? IdleConnections : requestedCount));
                await AcquireIdleConnectionsAsync(
                    count,
                    forceIdleValidation: primer is null,
                    oldestFirst: true,
                    maxConcurrency: maxConcurrency,
                    primer: primer,
                    cancellationToken: linked.Token,
                    validationCoordinator: validationCoordinator).ConfigureAwait(false);
            }
            finally
            {
                _maintenanceGate.Release();
            }
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task PrewarmWorkerAsync(
        int target,
        bool demandPrewarm,
        CancellationToken cancellationToken)
    {
        while (await CreatePrewarmedConnectionAsync(
                   target, demandPrewarm, cancellationToken).ConfigureAwait(false))
        {
        }
    }

    private async Task AcquireIdleConnectionsAsync(
        int count,
        bool forceIdleValidation,
        bool oldestFirst,
        int maxConcurrency,
        Func<T, CancellationToken, ValueTask>? primer,
        CancellationToken cancellationToken,
        WarmValidationCoordinator? validationCoordinator)
    {
        count = Math.Clamp(count, 0, _maxConnections);
        if (count == 0) return;

        var remaining = count;
        var workerCount = Math.Min(count, Math.Max(1, maxConcurrency));
        var workers = Enumerable.Range(0, workerCount).Select(async _ =>
        {
            while (Interlocked.Decrement(ref remaining) >= 0)
            {
                using var connection = await GetConnectionLockAsync(
                        SemaphorePriority.Low,
                        cancellationToken,
                        forceIdleValidation,
                        oldestFirst,
                        preserveIdleAge: true,
                        // Background DATE refreshes must not look like queued
                        // health demand. Primers execute real STAT work and remain
                        // visible to routing and diagnostics.
                        trackPendingAcquisition: primer is not null,
                        validationCoordinator: validationCoordinator)
                    .ConfigureAwait(false);
                if (primer is null) continue;
                try
                {
                    using var validationLease = validationCoordinator is null
                        ? null
                        : await validationCoordinator.EnterAsync(cancellationToken)
                            .ConfigureAwait(false);
                    await primer(connection.Connection, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    // A cancelled or failed pipeline may leave unread replies on
                    // the command stream. Never return that socket to the pool.
                    connection.Replace(exception is OperationCanceledException
                        ? "primer-cancelled" : "primer-failed");
                    throw;
                }
            }
        });
        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    private async Task<bool> CreatePrewarmedConnectionAsync(
        int target,
        bool demandPrewarm,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _sweepCts.Token);
        await _creationGate.WaitAsync(linked.Token).ConfigureAwait(false);
        var reservationHeld = false;
        try
        {
            if (!TryReservePrewarmCreation(target)) return false;
            reservationHeld = true;

            (bool Created, T Connection) speculative;
            try
            {
                speculative = await TryCreatePrewarmedConnectionAsync(
                        linked.Token, demandPrewarm)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                if (_connectionCapacityRejected?.Invoke(e) == true)
                    ReduceConnectionCapacity(e);
                throw;
            }

            if (!speculative.Created) return false;

            if (!TryPublishPrewarmedConnection(speculative.Connection))
            {
                DisposeConnection(speculative.Connection);
                ReportLifecycle("removed", Volatile.Read(ref _disposed) == 1
                    ? "pool-disposed" : "late-creation-unused", speculative.Connection, CaptureLifecycleContext());
                return false;
            }

            reservationHeld = false;
            RaiseEffectiveCapacityToLive();
            SignalIdleAvailable();
            TriggerConnectionPoolChangedEvent();
            return true;
        }
        finally
        {
            if (reservationHeld) ReleaseConnectionCreationReservation();
            _creationGate.Release();
        }
    }

    private bool TryReservePrewarmCreation(int target)
    {
        lock (_idleLock)
        {
            if (Volatile.Read(ref _disposed) == 1 ||
                _prewarmSuspensions.Count > 0) return false;
            var effectiveTarget = Math.Min(target, _effectiveMaxConnections);
            if (_live + _inFlightCreations >= effectiveTarget) return false;
            _inFlightCreations++;
            return true;
        }
    }

    private bool TryPublishPrewarmedConnection(T connection)
    {
        lock (_idleLock)
        {
            if (Volatile.Read(ref _disposed) == 1) return false;
            if (_prewarmSuspensions.Count > 0 &&
                _idleConnections.Count >= _prewarmSuspensions.Values.Min()) return false;
            _inFlightCreations--;
            Interlocked.Increment(ref _live);
            var now = Environment.TickCount64;
            _idleConnections.Push(new Pooled(connection, now, now));
            return true;
        }
    }

    private async Task<ConnectionLock<T>> GetConnectionLockAsync(
        SemaphorePriority priority,
        CancellationToken cancellationToken,
        bool forceIdleValidation,
        bool oldestFirst,
        bool preserveIdleAge,
        bool trackPendingAcquisition,
        WarmValidationCoordinator? validationCoordinator = null)
    {
        BeginOperation();
        if (trackPendingAcquisition)
            Interlocked.Increment(ref _pendingAcquisitions);
        TriggerConnectionPoolChangedEvent();
        try
        {
            return await GetConnectionLockCoreAsync(
                    priority, cancellationToken, forceIdleValidation,
                    oldestFirst, preserveIdleAge, validationCoordinator)
                .ConfigureAwait(false);
        }
        finally
        {
            if (trackPendingAcquisition)
                Interlocked.Decrement(ref _pendingAcquisitions);
            TriggerConnectionPoolChangedEvent();
            EndOperation();
        }
    }

    /* =================== idle sweeper (background) ================================= */

    private async Task SweepLoop()
    {
        try
        {
            var rollingRefreshInterval = GetRollingWarmRefreshInterval();
            var interval = IdleTimeout / 2;
            if (_warmConnectionRefreshInterval.HasValue)
                interval = Min(interval, Min(
                    rollingRefreshInterval,
                    _warmMaintenanceRetryInterval));
            var nextWarmRefreshAt = DateTimeOffset.UtcNow + rollingRefreshInterval;
            var failedRefreshRetry = _warmConnectionRefreshInterval.HasValue
                ? Min(_warmMaintenanceRetryInterval, _warmConnectionRefreshInterval.Value)
                : _warmMaintenanceRetryInterval;
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(_sweepCts.Token).ConfigureAwait(false))
            {
                SweepOnce();
                if (_warmConnectionRefreshInterval.HasValue &&
                    Volatile.Read(ref _prewarmingActivated) == 1 &&
                    Volatile.Read(ref _pendingAcquisitions) == 0 &&
                    (ActiveConnections == 0 || IdleConnections > 0))
                {
                    try
                    {
                        var poolIdle = ActiveConnections == 0;
                        // A startup or restore prewarm may have yielded to real
                        // work or another provider's handshakes. Retry missing
                        // warm capacity opportunistically while the pool is idle.
                        // Establish and validate the small ready floor before
                        // growing the rest of the idle pool. Otherwise a large
                        // or slow speculative fill can keep the maintenance gate
                        // busy until every useful connection has gone stale.
                        var warmFloor = GetWarmFloorConnections();
                        var startedBelowFloor = poolIdle && IdleConnections < warmFloor;
                        if (startedBelowFloor)
                        {
                            // A provider that has lost every socket cannot recover if
                            // ordinary maintenance always yields to foreground work on
                            // other pools. Let only this cold ready-floor recovery wait
                            // for the budget's bounded speculative handshake quota; it
                            // still cannot consume a foreground creation lane.
                            var recoverColdReadyFloor = LiveConnections == 0 && warmFloor > 0;
                            await PrewarmAsync(
                                    warmFloor,
                                    demandPrewarm: recoverColdReadyFloor,
                                    cancellationToken: _sweepCts.Token)
                                .ConfigureAwait(false);
                        }

                        var warmFloorReady = WarmConnections >= warmFloor;
                        var now = DateTimeOffset.UtcNow;
                        if (IdleConnections > 0 &&
                            (!warmFloorReady || now >= nextWarmRefreshAt))
                        {
                            var refreshCount = Math.Min(
                                WarmValidationBatchSize, IdleConnections);
                            var attempted = await TryRefreshWarmConnectionsAsync(
                                    refreshCount,
                                    refreshCount,
                                    _sweepCts.Token)
                                .ConfigureAwait(false);
                            warmFloorReady = WarmConnections >= warmFloor;
                            if (attempted && warmFloorReady)
                            {
                                failedRefreshRetry = Min(
                                    _warmMaintenanceRetryInterval,
                                    _warmConnectionRefreshInterval.Value);
                                nextWarmRefreshAt =
                                    DateTimeOffset.UtcNow + rollingRefreshInterval;
                            }
                            else
                            {
                                nextWarmRefreshAt = DateTimeOffset.UtcNow +
                                                    Min(failedRefreshRetry, rollingRefreshInterval);
                                failedRefreshRetry = Min(
                                    failedRefreshRetry + failedRefreshRetry,
                                    _warmConnectionRefreshInterval.Value);
                            }
                        }

                        if (poolIdle &&
                            !startedBelowFloor &&
                            warmFloorReady &&
                            IdleConnections < _minimumIdleConnections)
                        {
                            var expansionTarget = Math.Min(
                                _minimumIdleConnections,
                                LiveConnections + IdlePrewarmExpansionBatchSize);
                            await PrewarmAsync(expansionTarget, _sweepCts.Token)
                                .ConfigureAwait(false);
                        }

                        UpdateWarmFloorState(WarmConnections, warmFloor);
                    }
                    catch (OperationCanceledException) when (_sweepCts.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        var warmFloor = GetWarmFloorConnections();
                        UpdateWarmFloorState(WarmConnections, warmFloor);
                        nextWarmRefreshAt = DateTimeOffset.UtcNow + failedRefreshRetry;
                        failedRefreshRetry = Min(
                            failedRefreshRetry + failedRefreshRetry,
                            _warmConnectionRefreshInterval.Value);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            /* normal on disposal */
        }
    }

    private static TimeSpan Min(TimeSpan first, TimeSpan second) =>
        first <= second ? first : second;

    private TimeSpan GetRollingWarmRefreshInterval()
    {
        if (!_warmConnectionRefreshInterval.HasValue)
            return _warmMaintenanceRetryInterval;

        var batches = Math.Max(
            1,
            (_minimumIdleConnections + WarmValidationBatchSize - 1) /
            WarmValidationBatchSize);
        var cadence = TimeSpan.FromTicks(Math.Max(
            1,
            _warmConnectionRefreshInterval.Value.Ticks / batches));
        var minimumCadence = Min(
            _warmConnectionRefreshInterval.Value,
            TimeSpan.FromMilliseconds(500));
        return cadence < minimumCadence ? minimumCadence : cadence;
    }

    private int GetWarmFloorConnections() =>
        Math.Min(
            _minimumWarmConnections,
            Volatile.Read(ref _effectiveMaxConnections));

    private void UpdateWarmFloorState(int warmConnections, int warmFloor)
    {
        if (warmFloor == 0) return;

        var now = Environment.TickCount64;
        if (warmConnections >= warmFloor)
        {
            _warmFloorBelowSince = 0;
            if (!_warmFloorWarningRaised) return;
            _warmFloorWarningRaised = false;
            _onWarmFloorStateChanged?.Invoke(warmConnections, warmFloor, true);
            return;
        }

        if (_warmFloorBelowSince == 0)
        {
            _warmFloorBelowSince = now;
            return;
        }

        if (_warmFloorWarningRaised ||
            unchecked(now - _warmFloorBelowSince) < WarmFloorWarningDelay.TotalMilliseconds)
            return;

        _warmFloorWarningRaised = true;
        _onWarmFloorStateChanged?.Invoke(warmConnections, warmFloor, false);
    }

    private void SweepOnce()
    {
        var now = Environment.TickCount64;
        var expired = new List<T>();
        var isAnyConnectionFreed = false;

        lock (_idleLock)
        {
            var survivors = new List<Pooled>();
            var remainingExpirations = Math.Max(0, _idleConnections.Count - _minimumIdleConnections);
            while (_idleConnections.TryPop(out var item))
            {
                if (remainingExpirations > 0 && item.IsIdleExpired(IdleTimeout, now))
                {
                    expired.Add(item.Connection);
                    remainingExpirations--;
                }
                else
                    survivors.Add(item);
            }

            // Preserve original LIFO order.
            for (var i = survivors.Count - 1; i >= 0; i--)
                _idleConnections.Push(survivors[i]);
        }

        foreach (var connection in expired)
        {
            DisposeConnection(connection);
            Interlocked.Decrement(ref _live);
            ReportLifecycle("removed", "idle-expired", connection, default);
            isAnyConnectionFreed = true;
        }

        if (isAnyConnectionFreed ||
            WarmConnections != Volatile.Read(ref _lastReportedWarmConnections))
            TriggerConnectionPoolChangedEvent();
    }

    /* ------------------------- dispose helpers ------------------------------------ */

    private void DisposeConnection(T conn)
    {
        try
        {
            if (conn is IDisposable d)
                d.Dispose();
        }
        finally
        {
            _connectionBudget?.ReleaseConnection(_useRecoveryCapacity);
        }
    }

    /* -------------------------- IAsyncDisposable ---------------------------------- */

    public async ValueTask DisposeAsync()
    {
        Task operationsDrained;
        MaintenanceWorkGeneration maintenanceWork;
        lock (_idleLock)
        {
            if (_disposed == 1) return;
            _disposed = 1;
            operationsDrained = _operationsDrained.Task;
            maintenanceWork = _maintenanceWork;
        }

        await _sweepCts.CancelAsync();
        maintenanceWork.Retire();
        CancelIdleWaiters();

        try
        {
            await _sweeperTask.ConfigureAwait(false); // await clean sweep exit
        }
        catch (OperationCanceledException)
        {
            /* ignore */
        }

        // All acquisition, prewarm and validation work observes _sweepCts. Wait
        // for it to unwind before disposing the synchronization primitives it uses.
        await operationsDrained.ConfigureAwait(false);

        // Drain and dispose cached items.
        List<T> idle;
        lock (_idleLock)
        {
            idle = new List<T>(_idleConnections.Count);
            while (_idleConnections.TryPop(out var item))
                idle.Add(item.Connection);
        }

        foreach (var connection in idle)
        {
            DisposeConnection(connection);
            Interlocked.Decrement(ref _live);
            ReportLifecycle("removed", "pool-disposed", connection, default);
        }

        _sweepCts.Dispose();
        _maintenanceGate.Dispose();
        _creationGate.Dispose();
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }

    /* ----------------------------- IDisposable ------------------------------------ */

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class PrewarmSuspension(ConnectionPool<T> owner, long suspensionId) : IDisposable
    {
        private ConnectionPool<T>? _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.ResumePrewarming(suspensionId);
        }
    }

    private sealed class MaintenanceWorkGeneration
    {
        private readonly object _lock = new();
        private readonly CancellationTokenSource _cancellation = new();
        private int _leases;
        private bool _retired;

        public Lease Acquire()
        {
            lock (_lock)
            {
                if (_retired)
                    throw new InvalidOperationException("Cannot acquire a retired maintenance generation.");
                _leases++;
                return new Lease(this, _cancellation.Token);
            }
        }

        public void Retire()
        {
            var dispose = false;
            lock (_lock)
            {
                if (_retired) return;
                _retired = true;
                _cancellation.Cancel();
                dispose = _leases == 0;
            }
            if (dispose) _cancellation.Dispose();
        }

        private void Release()
        {
            var dispose = false;
            lock (_lock)
            {
                _leases--;
                dispose = _retired && _leases == 0;
            }
            if (dispose) _cancellation.Dispose();
        }

        public sealed class Lease(
            MaintenanceWorkGeneration owner,
            CancellationToken token) : IDisposable
        {
            private MaintenanceWorkGeneration? _owner = owner;
            public CancellationToken Token { get; } = token;

            public void Dispose()
            {
                Interlocked.Exchange(ref _owner, null)?.Release();
            }
        }
    }
}
