using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using Serilog;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;

namespace NzbWebDAV.Clients.Usenet;

/// <summary>
/// This client is responsible for delegating NNTP commands to a connection pool.
///   * The connection pool enforces a maximum number of allowed connections
///   * When a connection is available, the NNTP command executes immediately
///   * When a connection is not available, the NNTP command waits until a connection becomes available.
///   * When multiple commands are awaiting a connection,
///     then BODY/ARTICLE commands have higher priority than STAT/HEAD/DATE commands.
/// </summary>
/// <param name="connectionPool"></param>
/// <param name="type"></param>
/// <param name="circuitBreaker"></param>
[SuppressMessage("ReSharper", "AccessToDisposedClosure")]
public class MultiConnectionNntpClient(
    ConnectionPool<INntpClient> connectionPool,
    ProviderType type,
    ProviderCircuitBreaker circuitBreaker,
    string host,
    long? byteLimit,
    long bytesUsedOffset,
    int priority,
    bool prepOnly,
    bool prepSpreadEnabled,
    int? pipeliningDepth = null,
    int? healthPipeliningDepth = null,
    string? providerId = null
) : NntpClient
{
    public string Id { get; } = string.IsNullOrWhiteSpace(providerId) ? host : providerId;
    public ProviderType ProviderType { get; } = type;
    public int Priority { get; } = priority;
    public string Host { get; } = host;
    public bool PrepOnly { get; } = prepOnly;
    public bool PrepSpreadEnabled { get; } = prepSpreadEnabled;

    public int? ConfiguredPipeliningDepth { get; } = pipeliningDepth;
    public int? ConfiguredHealthPipeliningDepth { get; } = healthPipeliningDepth;
    // null or non-positive = uncapped. Routing reads these to decide whether
    // this provider should be skipped when it has exhausted its block.
    public long? ByteLimit { get; } = byteLimit;
    public long BytesUsedOffset { get; } = bytesUsedOffset;
    public bool IsTripped => circuitBreaker.IsTripped;
    public int LiveConnections => connectionPool.LiveConnections;
    public int WarmConnections => connectionPool.WarmConnections;
    public int IdleConnections => connectionPool.IdleConnections;
    internal int PersistentIdleConnectionTarget => connectionPool.MinimumIdleConnections;
    internal int PersistentWarmConnectionTarget => connectionPool.MinimumWarmConnections;
    public int ActiveConnections => connectionPool.ActiveConnections;
    public int PendingAcquisitions => connectionPool.PendingAcquisitions;
    public int AvailableConnections => connectionPool.AvailableConnections;
    public int LowPriorityConnectionLimit => connectionPool.LowPriorityConnectionLimit;
    public int MaxConnections => connectionPool.MaxConnections;
    internal int EffectiveMaxConnections => connectionPool.EffectiveMaxConnections;

    private int _pendingSelections;
    public int PendingSelections => Volatile.Read(ref _pendingSelections);
    public void ReservePending() => Interlocked.Increment(ref _pendingSelections);
    public void ReleasePending() => Interlocked.Decrement(ref _pendingSelections);

    public bool HasSpareConnection(SemaphorePriority priority) =>
        connectionPool.GetAvailableConnections(priority) - PendingSelections > 0;

    internal void ActivateIdlePrewarming() => connectionPool.ActivateIdlePrewarming();

    internal void UpdatePriorityOdds(SemaphorePriorityOdds priorityOdds) =>
        connectionPool.UpdatePriorityOdds(priorityOdds);

    public Task PrewarmAsync(int targetConnections, CancellationToken cancellationToken) =>
        connectionPool.PrewarmAsync(targetConnections, cancellationToken);

    internal Task PrewarmForDemandAsync(
        int targetConnections,
        CancellationToken cancellationToken) =>
        connectionPool.PrewarmForDemandAsync(targetConnections, cancellationToken);

    public Task RefreshWarmConnectionsAsync(
        int count, int maxConcurrency, CancellationToken cancellationToken) =>
        connectionPool.RefreshWarmConnectionsAsync(count, maxConcurrency, cancellationToken);

    public Task PrimeHealthConnectionsAsync(
        IReadOnlyList<string> segmentIds,
        int count,
        int maxConcurrency,
        WarmValidationCoordinator validationCoordinator,
        CancellationToken cancellationToken)
    {
        if (segmentIds.Count == 0 || count <= 0) return Task.CompletedTask;

        var cursor = -1;
        return connectionPool.PrimeWarmConnectionsAsync(
            count,
            maxConcurrency,
            (connection, token) =>
            {
                var index = Interlocked.Increment(ref cursor) % segmentIds.Count;
                return PrimeStatConnectionAsync(connection, segmentIds[index], token);
            },
            cancellationToken,
            validationCoordinator);
    }

    public async Task<(int Received, int Found)> ProbeHealthCoverageAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        WarmValidationCoordinator validationCoordinator,
        CancellationToken cancellationToken)
    {
        var received = 0;
        var found = 0;
        await connectionPool.PrimeWarmConnectionsAsync(
                1,
                1,
                async (connection, token) =>
                {
                    await foreach (var result in connection.StatsPipelinedAsync(
                                           segmentIds, depth, token)
                                       .WithCancellation(token).ConfigureAwait(false))
                    {
                        if (received >= segmentIds.Count ||
                            !string.Equals(
                                result.SegmentId, segmentIds[received], StringComparison.Ordinal))
                            throw new InvalidDataException(
                                $"Health warm probe returned an invalid pipelined STAT response for {Host}.");

                        received++;
                        if (result.Exists) found++;
                    }
                },
                cancellationToken,
                validationCoordinator)
            .ConfigureAwait(false);

        if (received != segmentIds.Count)
            throw new IOException(
                $"Health warm probe for {Host} ended after {received} of {segmentIds.Count} STAT responses.");
        return (received, found);
    }

    private static async ValueTask PrimeStatConnectionAsync(
        INntpClient connection,
        string segmentId,
        CancellationToken cancellationToken)
    {
        var received = 0;
        await foreach (var _ in connection.StatsPipelinedAsync([segmentId], 1, cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
            received++;

        if (received != 1)
            throw new IOException(
                $"Health connection primer ended after {received} of 1 STAT responses.");
    }

    internal IDisposable SuspendPrewarming(int retainedIdleConnections, out int closedConnections) =>
        connectionPool.SuspendPrewarming(retainedIdleConnections, out closedConnections);

    internal int TrimIdleConnections(int retainedIdleConnections) =>
        connectionPool.TrimIdleConnections(retainedIdleConnections);

    public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Please connect within the connectionFactory");
    }

    public override Task<UsenetResponse> AuthenticateAsync(string user, string pass,
        CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Please authenticate within the connectionFactory");
    }

    public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken ct)
    {
        return RunWithConnection(
            "STAT",
            SemaphorePriority.Low,
            (connection, _) => connection.StatAsync(segmentId, ct),
            onConnectionReadyAgain: null,
            ct
        );
    }

    internal Task<UsenetStatResponse> StatRecoveryOnceAsync(
        SegmentId segmentId, CancellationToken ct)
    {
        return RunWithConnection(
            "STAT",
            SemaphorePriority.Low,
            (connection, _) => connection.StatAsync(segmentId, ct),
            onConnectionReadyAgain: null,
            ct,
            retryCount: 0
        );
    }

    public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken ct)
    {
        return RunWithConnection(
            "HEAD",
            SemaphorePriority.Low,
            (connection, _) => connection.HeadAsync(segmentId, ct),
            onConnectionReadyAgain: null,
            ct
        );
    }

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct)
    {
        return RunWithConnection(
            "BODY",
            GetDownloadPriority(ct),
            (connection, onDone) => connection.DecodedBodyAsync(segmentId, onDone, ct),
            onConnectionReadyAgain: null,
            ct
        );
    }

    public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync
    (
        SegmentId segmentId,
        CancellationToken ct
    )
    {
        return RunWithConnection(
            "ARTICLE",
            GetDownloadPriority(ct),
            (connection, onDone) => connection.DecodedArticleAsync(segmentId, onDone, ct),
            onConnectionReadyAgain: null,
            ct
        );
    }

    public override Task<UsenetDateResponse> DateAsync(CancellationToken ct)
    {
        return RunWithConnection(
            "DATE",
            SemaphorePriority.Low,
            (connection, _) => connection.DateAsync(ct),
            onConnectionReadyAgain: null,
            ct
        );
    }

    public override void CloseIdleConnections(string? targetHost = null)
    {
        if (targetHost == null || string.Equals(targetHost, Host, StringComparison.OrdinalIgnoreCase))
            connectionPool.CloseIdleConnections();
    }

    public override IDisposable SuspendIdlePrewarming(string? targetHost = null)
    {
        if (targetHost == null || string.Equals(targetHost, Host, StringComparison.OrdinalIgnoreCase))
            return connectionPool.SuspendPrewarming(0, out _);
        return base.SuspendIdlePrewarming(targetHost);
    }

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync
    (
        SegmentId segmentId,
        Action<ArticleBodyResult>? onConnectionReadyAgain,
        CancellationToken ct
    )
    {
        return RunWithConnection(
            "BODY",
            GetDownloadPriority(ct),
            (connection, onDone) => connection.DecodedBodyAsync(segmentId, onDone, ct),
            onConnectionReadyAgain,
            ct
        );
    }

    public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync
    (
        SegmentId segmentId,
        Action<ArticleBodyResult>? onConnectionReadyAgain,
        CancellationToken ct
    )
    {
        return RunWithConnection(
            "ARTICLE",
            GetDownloadPriority(ct),
            (connection, onDone) => connection.DecodedArticleAsync(segmentId, onDone, ct),
            onConnectionReadyAgain,
            ct
        );
    }

    private async Task<T> RunWithConnection<T>
    (
        string name,
        SemaphorePriority priority,
        Func<INntpClient, Action<ArticleBodyResult>, Task<T>> command,
        Action<ArticleBodyResult>? onConnectionReadyAgain,
        CancellationToken ct,
        int retryCount = 1
    ) where T : UsenetResponse
    {
        if (!circuitBreaker.TryBeginAttempt(out var halfOpenProbe))
            throw new ProviderCircuitOpenException(Host);

        var attempt = ct.GetContext<ProviderAttemptContext>();
        try
        {
            while (retryCount >= 0)
            {
                ConnectionLock<INntpClient>? connectionLock = null;
                var callbackLock = new object();
                var commandReturned = false;
                ArticleBodyResult? deferredConnectionResult = null;
                try
                {
                    connectionLock = await AcquireProviderConnectionAsync(
                        priority, attempt, ct).ConfigureAwait(false);
                    // Cancellation before dispatch leaves a synchronized, unused
                    // socket. Return it through the acquisition failure path.
                    ct.ThrowIfCancellationRequested();
                    if (ct.GetContext<ProviderAttemptWireState>() is { } wire && !wire.TryMarkOnWire())
                        throw new OperationCanceledException(ct);
                    attempt?.ArmCommandTimeout?.Invoke();
                }
                catch (Exception e) when (e.IsCancellationException())
                {
                    // A provider that could not connect before its attempt
                    // deadline has failed. Without this, a hung connect never
                    // counts, and each request after the cooldown waits it out.
                    if (connectionLock is null && CouldNotConnectBeforeDeadline(ct))
                        circuitBreaker.RecordFailure(halfOpenProbe);
                    LogException(() => connectionLock?.Dispose());
                    LogException(() => onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved));
                    throw;
                }
                catch (Exception e)
                {
                    if (e is not ConnectionAcquisitionTimeoutException &&
                        !e.TryGetCausingException(out UsenetConnectionLimitException _))
                        circuitBreaker.RecordFailure(halfOpenProbe);
                    LogException(() => connectionLock?.Replace("acquisition-failed"));
                    LogException(() => connectionLock?.Dispose());
                    // Ready-peer reroutes have their own structured acquisition log.
                    if (e is not ConnectionAcquisitionTimeoutException { IsPlaybackReroute: true })
                        Log.Debug(e, "Error getting connection-lock. Failing over to another provider.");
                    LogException(() => onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved));
                    throw;
                }

                T? result;
                try
                {
                    result = await command(connectionLock.Connection, OnConnectionReadyAgain).ConfigureAwait(false);
                    ArticleBodyResult? deferred;
                    lock (callbackLock)
                    {
                        commandReturned = true;
                        deferred = deferredConnectionResult;
                        deferredConnectionResult = null;
                    }

                    if (deferred.HasValue)
                        HandleConnectionReadyAgain(deferred.Value);
                }
                catch (Exception e) when (e.IsCancellationException())
                {
                    LogException(() => connectionLock?.Replace($"{name.ToLowerInvariant()}-cancelled"));
                    LogException(() => connectionLock?.Dispose());
                    LogException(() => onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved));
                    throw;
                }
                catch (Exception e) when (e.TryGetCausingException(out UsenetArticleNotFoundException _))
                {
                    // A completed 430/423 response leaves the NNTP command stream in
                    // sync. Reuse the socket and let MultiProvider fail over directly;
                    // retrying the same provider only extends prep tails and drains the
                    // warm pool when an article is genuinely absent.
                    LogException(() => connectionLock?.Dispose());
                    LogException(() => onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved));
                    throw;
                }
                catch (Exception e) when (name is "BODY" or "ARTICLE" && e.TryGetCausingException(out TimeoutException _))
                {
                    // Read-timeout on BODY/ARTICLE means the provider stopped responding
                    // mid-command. A fresh socket to the same provider is unlikely to fare
                    // any better, and burning another timeout retrying here just doubles
                    // the wait before MultiProviderNntpClient can fall over to the next
                    // provider. Replace the socket (the read may have left partial bytes
                    // on the wire) and propagate so the outer provider loop moves on.
                    circuitBreaker.RecordFailure(halfOpenProbe);
                    LogException(() => connectionLock?.Replace($"{name.ToLowerInvariant()}-timeout"));
                    LogException(() => connectionLock?.Dispose());
                    LogException(() => onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved));
                    throw;
                }
                catch (Exception e)
                {
                    LogException(() => connectionLock?.Replace($"{name.ToLowerInvariant()}-failed"));
                    LogException(() => connectionLock?.Dispose());
                    if (retryCount > 0)
                    {
                        if (ct.GetContext<ProviderAttemptWireState>() is { } retryWire
                            && !retryWire.TryResetToPending())
                        {
                            LogException(() => onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved));
                            throw new OperationCanceledException(ct);
                        }
                        Log.Debug(e, $"Error executing nntp {name} command. Retrying with a new connection.");
                        retryCount--;
                        continue;
                    }

                    // Count the logical operation only after its fresh-socket
                    // retry also fails. A recovered retry is a provider success,
                    // not two failures followed by a success.
                    circuitBreaker.RecordFailure(halfOpenProbe);
                    Log.Warning(e, $"Error executing nntp {name} command.");
                    LogException(() => onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved));
                    throw;
                }

                circuitBreaker.RecordSuccess(halfOpenProbe);

                // stat, head, and date
                if (name is "STAT" or "HEAD" or "DATE")
                {
                    LogException(() => connectionLock?.Dispose());
                }

                // body and article
                else if ((result?.Success ?? false) == false)
                {
                    LogException(() => connectionLock?.Dispose());
                    LogException(() => onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved));
                }

                return result!;

                void OnConnectionReadyAgain(ArticleBodyResult articleBodyResult)
                {
                    lock (callbackLock)
                    {
                        // A synchronous NotRetrieved belongs to a command that is
                        // about to throw and may still fail over to another provider.
                        // A background NotRetrieved after a successful response means
                        // the body was interrupted and this socket must be replaced.
                        if (!commandReturned && articleBodyResult == ArticleBodyResult.NotRetrieved)
                        {
                            deferredConnectionResult = articleBodyResult;
                            return;
                        }
                    }

                    HandleConnectionReadyAgain(articleBodyResult);
                }

                void HandleConnectionReadyAgain(ArticleBodyResult articleBodyResult)
                {
                    if (articleBodyResult == ArticleBodyResult.NotRetrieved)
                        LogException(() => connectionLock?.Replace(
                            ct.IsCancellationRequested ? "body-cancelled" : "body-incomplete"));

                    LogException(() => connectionLock?.Dispose());
                    // The command already returned a usable response, so release the
                    // outer download permit even when its background body was aborted.
                    LogException(() => onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved));
                }
            }

            Log.Error("Unreachable code reached");
            throw new InvalidOperationException("Unreachable code ");
        }
        finally
        {
            circuitBreaker.EndAttempt(halfOpenProbe);
        }
    }

    public override IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth, CancellationToken cancellationToken)
        => RunPipelinedAsync(
            (c, token) => c.StatsPipelinedAsync(segmentIds, depth, token),
            segmentIds.Count,
            cancellationToken);

    internal IAsyncEnumerable<PipelinedStatResult> StatsPipelinedRecoveryProbeAsync(
        IReadOnlyList<string> segmentIds, int depth, CancellationToken cancellationToken)
        => RunPipelinedAsync(
            (c, token) => c.StatsPipelinedAsync(segmentIds, depth, token),
            segmentIds.Count,
            cancellationToken,
            allowDuringCooldown: true);

    public override IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth, CancellationToken cancellationToken)
        => RunPipelinedAsync(
            (c, token) => c.DecodedBodiesPipelinedAsync(segmentIds, depth, token),
            segmentIds.Count,
            cancellationToken);

    public override IAsyncEnumerable<PipelinedArticleResult> DecodedArticlesPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth, CancellationToken cancellationToken)
        => RunPipelinedAsync(
            (c, token) => c.DecodedArticlesPipelinedAsync(segmentIds, depth, token),
            segmentIds.Count,
            cancellationToken);

    private async IAsyncEnumerable<T> RunPipelinedAsync<T>(
        Func<INntpClient, CancellationToken, IAsyncEnumerable<T>> batchFactory,
        int expectedCount,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        bool allowDuringCooldown = false)
    {
        var admitted = allowDuringCooldown
            ? circuitBreaker.TryBeginRecoveryProbe(out var halfOpenProbe)
            : circuitBreaker.TryBeginAttempt(out halfOpenProbe);
        if (!admitted)
            throw new ProviderCircuitOpenException(Host);

        var priority = GetDownloadPriority(cancellationToken);
        var attempt = cancellationToken.GetContext<ProviderAttemptContext>();
        try
        {
            ConnectionLock<INntpClient> connectionLock;
            try
            {
                connectionLock = await AcquireProviderConnectionAsync(
                    priority, attempt, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e.IsCancellationException())
            {
                if (CouldNotConnectBeforeDeadline(cancellationToken))
                    circuitBreaker.RecordFailure(halfOpenProbe);
                throw;
            }
            catch (Exception e)
            {
                if (e is not ConnectionAcquisitionTimeoutException &&
                    !e.TryGetCausingException(out UsenetConnectionLimitException _))
                    circuitBreaker.RecordFailure(halfOpenProbe);
                throw;
            }

            var completed = false;
            var received = 0;
            var firstResponseMs = -1L;
            var connectionId = RuntimeHelpers.GetHashCode(connectionLock.Connection);
            var commandStopwatch = Stopwatch.StartNew();
            try
            {
                // The command timer starts only after a usable connection has been
                // acquired, so a socket that finished its handshake late still gets a
                // full command window instead of the tail of an exhausted deadline.
                // Pipelined BODY transfers pass Timeout.InfiniteTimeSpan for CommandTimeout
                // so healthy multi-segment chunks are governed by BodyReadInactivityContext
                // rather than an arbitrary total chunk wall-clock cap.
                var hasCommandWindow = attempt is not null
                    && attempt.CommandTimeout != Timeout.InfiniteTimeSpan
                    && attempt.CommandTimeout > TimeSpan.Zero;
                using var commandCts = hasCommandWindow
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                    : null;
                var commandWindow = hasCommandWindow
                    ? attempt!.CommandTimeout + (attempt.CommandTimeoutPerResponse ?? TimeSpan.Zero) * expectedCount
                    : TimeSpan.Zero;
                commandCts?.CancelAfter(commandWindow);
                // BaseNntpClient buffers an entire pipelined STAT depth window
                // before yielding, and UsenetClient enforces per-line response
                // inactivity natively on every line. Arming an outer per-yield
                // timer here would cap the whole 32-64 article batch to a
                // single-response timeout. Forward the attempt context to the
                // transport token instead, and retain the outer timer for
                // streaming transports (and mock test clients).
                var transportOwnsStatInactivity =
                    typeof(T) == typeof(PipelinedStatResult) &&
                    connectionLock.Connection is BaseNntpClient;
                using var inactivityCts = attempt?.ResponseInactivityTimeout is null || transportOwnsStatInactivity
                    ? null
                    : CancellationTokenSource.CreateLinkedTokenSource(
                        commandCts?.Token ?? cancellationToken);
                var commandToken = inactivityCts?.Token ?? commandCts?.Token ?? cancellationToken;
                // CancellationTokenSource linking preserves cancellation but not
                // our out-of-band token context. Forward the playback BODY silence
                // policy and transport STAT inactivity timeout to commandToken.
                var bodyReadContext =
                    cancellationToken.GetContext<BodyReadInactivityContext>();
                using var forwardedBodyReadContext =
                    bodyReadContext is null || commandToken == cancellationToken
                    ? null
                    : CancellationTokenContext.SetContext(commandToken, bodyReadContext);
                using var forwardedAttemptContext =
                    !transportOwnsStatInactivity || attempt is null || commandToken == cancellationToken
                    ? null
                    : CancellationTokenContext.SetContext(commandToken, attempt);
                inactivityCts?.CancelAfter(attempt!.ResponseInactivityTimeout!.Value);

                await using var enumerator = batchFactory(connectionLock.Connection, commandToken)
                    .GetAsyncEnumerator(commandToken);
                while (true)
                {
                    T current;
                    try
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            if (received != expectedCount)
                                throw new IOException(
                                    $"Pipelined batch ended after {received} of {expectedCount} responses.");

                            completed = true;
                            circuitBreaker.RecordSuccess(halfOpenProbe);
                            break;
                        }

                        current = enumerator.Current;
                        if (firstResponseMs < 0)
                            firstResponseMs = commandStopwatch.ElapsedMilliseconds;
                        inactivityCts?.CancelAfter(attempt!.ResponseInactivityTimeout!.Value);
                        received++;
                        if (received > expectedCount)
                            throw new IOException(
                                $"Pipelined batch returned more than the expected {expectedCount} responses.");
                    }
                    catch (OperationCanceledException e) when (
                        inactivityCts?.IsCancellationRequested == true &&
                        commandCts?.IsCancellationRequested != true &&
                        !cancellationToken.IsCancellationRequested)
                    {
                        // A connected health STAT socket that stops producing
                        // responses is already a straggler. Rotate it before the
                        // absolute command deadline so only its unresolved
                        // articles wait for fallback.
                        connectionLock.Replace("pipeline-response-timeout");
                        throw new PipelinedResponseStalledException(
                            $"Provider {Host} did not return the next pipelined response within " +
                            $"{attempt!.ResponseInactivityTimeout!.Value.TotalSeconds:0.###} seconds; " +
                            $"{DescribePipelinedAttempt()}.",
                            received,
                            e);
                    }
                    catch (OperationCanceledException e) when (
                        commandCts?.IsCancellationRequested == true &&
                        !cancellationToken.IsCancellationRequested)
                    {
                        // A command-window timeout replaces the socket but stays
                        // breaker-neutral, matching the previous provider-timeout
                        // semantics: synchronized slow spells must not trip every
                        // provider at once while recovery is still possible.
                        connectionLock.Replace("pipeline-command-timeout");
                        throw new TimeoutException(
                            $"Provider {Host} did not complete the pipelined batch within " +
                            $"{commandWindow.TotalSeconds:0.#} seconds after acquiring a connection; " +
                            $"{DescribePipelinedAttempt()}.",
                            e);
                    }
                    catch (UsenetPipelinedStatStalledException e)
                    {
                        // The transport buffered a healthy prefix, yielded it,
                        // then detected silence while draining the rest of this
                        // STAT batch. Rotate only the socket. The provider keeps
                        // serving its other lanes, and callers retry from the
                        // outer received count rather than replaying the prefix.
                        connectionLock.Replace("pipeline-response-stalled");
                        throw new PipelinedResponseStalledException(
                            $"Provider {Host} did not return the next pipelined response; " +
                            $"{e.Message} " +
                            $"{DescribePipelinedAttempt()}.",
                            received,
                            e);
                    }
                    catch (ReadInactivityTimeoutException)
                    {
                        // One BODY stopped making byte progress. Replace the
                        // wedged socket so the caller can retry the unresolved
                        // segment, but keep this breaker-neutral: a single stale
                        // connection is not evidence that the provider is down.
                        connectionLock.Replace("pipeline-body-inactivity");
                        throw;
                    }
                    catch (Exception e) when (!e.IsCancellationException())
                    {
                        circuitBreaker.RecordFailure(halfOpenProbe);
                        connectionLock.Replace("pipeline-failed");
                        throw;
                    }

                    yield return current;
                }
            }
            finally
            {
                if (!completed) connectionLock.Replace(cancellationToken.IsCancellationRequested
                    ? "pipeline-cancelled" : "pipeline-incomplete");
                connectionLock.Dispose();
            }

            string DescribePipelinedAttempt() =>
                $"responses={received}/{expectedCount}, " +
                $"firstResponseMs={(firstResponseMs < 0 ? "none" : firstResponseMs)}, " +
                $"elapsedMs={commandStopwatch.ElapsedMilliseconds}, " +
                $"connection={connectionId:x8}, " +
                $"poolLive={connectionPool.LiveConnections}, " +
                $"poolActive={connectionPool.ActiveConnections}, " +
                $"poolIdle={connectionPool.IdleConnections}, " +
                $"poolPending={connectionPool.PendingAcquisitions}";
        }
        finally
        {
            circuitBreaker.EndAttempt(halfOpenProbe);
        }
    }

    // Only the attempt deadline counts, and only when the pool has no live
    // connection. A caller abort proves nothing, and a busy pool is saturated,
    // not unreachable.
    private bool CouldNotConnectBeforeDeadline(CancellationToken ct) =>
        ct.IsCancellationRequested &&
        connectionPool.LiveConnections == 0 &&
        ct.GetContext<ProviderAttemptCallerContext>() is { } caller &&
        !caller.CallerToken.IsCancellationRequested;

    private async Task<ConnectionLock<INntpClient>> AcquireProviderConnectionAsync(
        SemaphorePriority priority,
        ProviderAttemptContext? attempt,
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var outcome = "interrupted";
        var diagnostics = PlaybackDiagnosticContext.Current;
        var traceAcquisition = priority == SemaphorePriority.High &&
            Log.IsEnabled(Serilog.Events.LogEventLevel.Debug);
        var startLive = connectionPool.LiveConnections;
        var startIdle = connectionPool.IdleConnections;
        var startPending = connectionPool.PendingAcquisitions;
        var startCreating = connectionPool.InFlightCreations;
        var peerChecks = 0;
        var peerReadyAtMs = -1L;
        var maxPeerCheckMs = 0L;
        try
        {
            // Wait for the local background-health connection budget BEFORE
            // arming the provider's acquisition timeout so waiting behind
            // sibling lanes does not look like an unresponsive provider pool.
            var healthPermit = !BackgroundHealthBudget.IsPermitHeldByCaller &&
                               BackgroundHealthBudget.Current is { } healthBudget
                ? await healthBudget.AcquireAsync(cancellationToken).ConfigureAwait(false)
                : null;
            using var suppressNestedBudget = healthPermit is null
                ? null
                : BackgroundHealthBudget.SuppressNestedAcquisition();
            try
            {
                ConnectionLock<INntpClient> acquiredConnection;
                var playback = priority == SemaphorePriority.High
                    ? cancellationToken.GetContext<PlaybackAcquisitionContext>()
                    : null;
                if (attempt is null && playback is null)
                {
                    acquiredConnection = await connectionPool
                        .GetConnectionLockAsync(priority, cancellationToken)
                        .ConfigureAwait(false);
                    outcome = "acquired";
                    return WrapWithHealthPermit(acquiredConnection, healthPermit);
                }

                using var acquisitionCts =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (attempt is not null) acquisitionCts.CancelAfter(attempt.AcquisitionTimeout);
                var rerouted = false;
                var acquisition = connectionPool.GetConnectionLockAsync(priority, acquisitionCts.Token);
                try
                {
                    if (playback is not null)
                    {
                        while (!acquisition.IsCompleted)
                        {
                            var remainingGrace = playback.Grace - timer.Elapsed;
                            var delay = remainingGrace > TimeSpan.Zero ? remainingGrace : playback.Poll;
                            if (delay <= TimeSpan.Zero) delay = TimeSpan.FromMilliseconds(1);
                            await Task.WhenAny(acquisition, Task.Delay(delay, acquisitionCts.Token))
                                .ConfigureAwait(false);
                            if (acquisition.IsCompleted) break;
                            acquisitionCts.Token.ThrowIfCancellationRequested();
                            if (timer.Elapsed < playback.Grace) continue;
                            var checkStartedAt = timer.ElapsedMilliseconds;
                            peerChecks++;
                            var peerReady = playback.HasReadyAlternative();
                            maxPeerCheckMs = Math.Max(maxPeerCheckMs,
                                timer.ElapsedMilliseconds - checkStartedAt);
                            if (peerReady)
                            {
                                // Cancel only acquisition, then observe its actual result.
                                // A socket that wins this race is still returned for use.
                                rerouted = true;
                                peerReadyAtMs = timer.ElapsedMilliseconds;
                                acquisitionCts.Cancel();
                                break;
                            }
                        }
                    }
                    acquiredConnection = await acquisition.ConfigureAwait(false);
                    outcome = "acquired";
                    return WrapWithHealthPermit(acquiredConnection, healthPermit);
                }
                catch (OperationCanceledException e) when (
                    acquisitionCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    await ObserveAbandonedAcquisitionAsync().ConfigureAwait(false);
                    outcome = rerouted ? "reroute" : "timeout";
                    throw new ConnectionAcquisitionTimeoutException(
                        (rerouted
                            ? $"Provider {Host} acquisition yielded to another ready playback provider; "
                            : $"Provider {Host} had no usable connection within {attempt!.AcquisitionTimeout.TotalSeconds:0.#} seconds; ") +
                        $"poolLive={connectionPool.LiveConnections}, " +
                        $"poolActive={connectionPool.ActiveConnections}, " +
                        $"poolIdle={connectionPool.IdleConnections}, " +
                        $"poolPending={connectionPool.PendingAcquisitions}.", e,
                        isPlaybackReroute: rerouted);
                }
                catch
                {
                    await ObserveAbandonedAcquisitionAsync().ConfigureAwait(false);
                    throw;
                }

                async Task ObserveAbandonedAcquisitionAsync()
                {
                    // This also covers cancellation or an unexpected callback failure
                    // racing with a successful acquisition, so no lease is abandoned.
                    acquisitionCts.Cancel();
                    try { (await acquisition.ConfigureAwait(false)).Dispose(); }
                    catch { /* The acquisition fault is observed; retain the outer cause. */ }
                }
            }
            catch
            {
                healthPermit?.Dispose();
                throw;
            }
        }
        finally
        {
            timer.Stop();
            if (traceAcquisition && (timer.ElapsedMilliseconds >= 100 || peerReadyAtMs >= 0))
                Log.Debug(
                    "nntp-acquisition providerId={ProviderId} provider={Provider} session={Session} request={Request} " +
                    "outcome={Outcome} callerCancelled={CallerCancelled} waitMs={WaitMs} " +
                    "peerChecks={PeerChecks} peerReadyAtMs={PeerReadyAtMs} afterPeerReadyMs={AfterPeerReadyMs} " +
                    "maxPeerCheckMs={MaxPeerCheckMs} startLive={StartLive} startIdle={StartIdle} " +
                    "startPending={StartPending} startCreating={StartCreating} " +
                    "live={Live} active={Active} idle={Idle} pending={Pending} creating={Creating} " +
                    "pendingSelections={PendingSelections} effectiveMax={EffectiveMax}",
                    Id, Host, diagnostics?.SessionId, diagnostics?.RequestId,
                    outcome, cancellationToken.IsCancellationRequested, timer.ElapsedMilliseconds,
                    peerChecks, peerReadyAtMs,
                    peerReadyAtMs < 0 ? -1 : timer.ElapsedMilliseconds - peerReadyAtMs,
                    maxPeerCheckMs, startLive, startIdle, startPending, startCreating,
                    connectionPool.LiveConnections, connectionPool.ActiveConnections,
                    connectionPool.IdleConnections, connectionPool.PendingAcquisitions,
                    connectionPool.InFlightCreations, PendingSelections, connectionPool.EffectiveMaxConnections);
            diagnostics?.RecordProviderPoolWait(
                Host,
                timer.ElapsedMilliseconds,
                outcome,
                connectionPool.LiveConnections,
                connectionPool.ActiveConnections,
                connectionPool.IdleConnections,
                connectionPool.PendingAcquisitions);
        }
    }

    internal sealed class ConnectionAcquisitionTimeoutException(
        string message,
        Exception innerException,
        bool isPlaybackReroute = false) : TimeoutException(message, innerException)
    {
        internal bool IsPlaybackReroute { get; } = isPlaybackReroute;
    }

    private static ConnectionLock<INntpClient> WrapWithHealthPermit(
        ConnectionLock<INntpClient> connection,
        IDisposable? healthPermit)
    {
        if (healthPermit is null) return connection;
        return new ConnectionLock<INntpClient>(
            connection.Connection,
            _ => { try { connection.Dispose(); } finally { healthPermit.Dispose(); } },
            (_, reason) => { try { connection.Replace(reason); connection.Dispose(); } finally { healthPermit.Dispose(); } });
    }

    private static SemaphorePriority GetDownloadPriority(CancellationToken ct)
    {
        return ct.GetContext<DownloadPriorityContext>()?.Priority ?? SemaphorePriority.Low;
    }

    private static void LogException(Action? action)
    {
        try
        {
            action?.Invoke();
        }
        catch (Exception e)
        {
            Log.Warning(e, "Unhandled exception");
        }
    }

    public override void Dispose()
    {
        connectionPool.Dispose();
        GC.SuppressFinalize(this);
    }
}
