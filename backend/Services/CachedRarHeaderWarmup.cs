using System.Diagnostics;
using System.Runtime.CompilerServices;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Utils;
using Serilog;

namespace NzbWebDAV.Services;

// Speculation owns no network or persistence capability. The queue takes a
// complete result once, after full verification, without joining the worker.
internal sealed class CachedRarHeaderWarmup : IDisposable
{
    internal static readonly TimeSpan DefaultPostHealthEvidenceGrace = TimeSpan.FromSeconds(5);

    private static readonly SemaphoreSlim GlobalWorker = new(1, 1);
    private static readonly ConditionalWeakTable<SemaphoreSlim, TailSlot> PostHealthTails = new();
    private readonly object _sync = new();
    private readonly SemaphoreSlim _worker;
    private readonly CancellationTokenSource _cancellation;
    private readonly CancellationTokenRegistration _callerCancellation;
    private readonly CancellationTokenRegistration _sigtermCancellation;
    private readonly Guid _jobId;
    private readonly Func<int> _validatedPrefixes;
    private DavMultipartFile.FilePart[]? _ready;
    private bool _sealed;

    private sealed class TailSlot
    {
        public readonly object Gate = new();
        public CancellationTokenSource? ActiveTail;
    }

    internal Task WorkerCompletion { get; }
    internal Task CleanupCompletion { get; private set; } = Task.CompletedTask;

    internal static CachedRarHeaderWarmup? TryStart(
        LazyRarProcessor.Result? result, Task? health, CancellationToken ct, Guid jobId)
    {
        // Internal experiment switch, deliberately absent from the settings UI.
        var enabled = Environment.GetEnvironmentVariable("NZBDAV_CACHED_RAR_HEADER_WARMUP") != "0";
        if (result is null || result.PendingParts.Length == 0 || result.UniformCompleteFileParts is not null)
            return null;
        var validated = 0;
        return TryStart(health, token => CachedRarHeaderParser.BuildCompleteMapAsync(result, token,
                validatedProgress: new InlineProgress<int>(value => Volatile.Write(ref validated, value))),
            ct, jobId, enabled, GlobalWorker, () => Volatile.Read(ref validated));
    }

    internal static CachedRarHeaderWarmup? TryStart(
        Task? health,
        Func<CancellationToken, Task<CachedRarHeaderParser.Outcome>> build,
        CancellationToken ct,
        Guid jobId,
        bool enabled,
        SemaphoreSlim worker,
        Func<int>? validatedPrefixes = null)
    {
        var reason = !enabled ? "disabled"
            : ct.IsCancellationRequested ? "cancelled"
            : health is null ? "no-health"
            : health.IsCompleted ? "health-complete"
            : null;
        if (reason is null && !TryAcquireWorker(worker, ct)) reason = "busy";
        if (reason is not null)
        {
            Log.Information("cached-rar-warmup nzo={NzoId} skip={Reason}", jobId, reason);
            return null;
        }

        try
        {
            return new CachedRarHeaderWarmup(health!, build, ct, jobId, worker, validatedPrefixes);
        }
        catch (Exception error)
        {
            worker.Release();
            Log.Warning("cached-rar-warmup nzo={NzoId} start-failed type={ErrorType}",
                jobId, error.GetType().Name);
            return null;
        }
    }

    internal static void CancelActivePostHealthTail(SemaphoreSlim? worker = null)
    {
        var target = worker ?? GlobalWorker;
        if (!PostHealthTails.TryGetValue(target, out var slot)) return;
        CancellationTokenSource? tail;
        lock (slot.Gate) tail = slot.ActiveTail;
        if (tail is not null) TryCancel(tail);
    }

    private static bool TryAcquireWorker(SemaphoreSlim worker, CancellationToken ct)
    {
        if (worker.Wait(0)) return true;

        // If the single worker is only finishing a previous job's post-health
        // evidence tail, preempt it so the incoming queue job can take over.
        if (!PostHealthTails.TryGetValue(worker, out var slot)) return false;
        CancellationTokenSource? tail;
        lock (slot.Gate) tail = slot.ActiveTail;
        if (tail is null) return false;

        TryCancel(tail);
        try
        {
            return worker.Wait(TimeSpan.FromMilliseconds(100), ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private CachedRarHeaderWarmup(
        Task health,
        Func<CancellationToken, Task<CachedRarHeaderParser.Outcome>> build,
        CancellationToken ct,
        Guid jobId,
        SemaphoreSlim worker,
        Func<int>? validatedPrefixes)
    {
        _worker = worker;
        _cancellation = new CancellationTokenSource();
        _callerCancellation = ct.Register(static state => TryCancel((CancellationTokenSource)state!), _cancellation);
        _sigtermCancellation = SigtermUtil.GetCancellationToken()
            .Register(static state => TryCancel((CancellationTokenSource)state!), _cancellation);
        _jobId = jobId;
        _validatedPrefixes = validatedPrefixes ?? (() => 0);
        // Do not pass a scheduling token: even an already cancelled worker must
        // enter finally and release admission. Memory reads run off the queue.
        WorkerCompletion = Task.Run(async () =>
        {
            var timer = Stopwatch.StartNew();
            try
            {
                using var process = Process.GetCurrentProcess();
                var cpuStart = process.TotalProcessorTime;
                _cancellation.Token.ThrowIfCancellationRequested();
                if (health.IsCompleted) return;
                var result = await build(_cancellation.Token).ConfigureAwait(false);
                lock (_sync)
                {
                    if (!_sealed && !_cancellation.IsCancellationRequested)
                        _ready = result.FileParts;
                }
                Log.Information(
                    "cached-rar-warmup nzo={NzoId} reason={Reason} prefixes={Prefixes} ready={Ready} ms={ElapsedMs} processCpuMs={CpuMs}",
                    jobId, result.Reason, result.PrefixesAttempted, result.FileParts is not null,
                    timer.ElapsedMilliseconds, (process.TotalProcessorTime - cpuStart).TotalMilliseconds);
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
                Log.Debug("cached-rar-warmup nzo={NzoId} cancelled ms={ElapsedMs} validatedPrefixes={ValidatedPrefixes}",
                    jobId, timer.ElapsedMilliseconds, _validatedPrefixes());
            }
            catch (Exception error)
            {
                // Observe every fault without changing the health outcome or
                // logging archive bytes, passwords or crypto material.
                Log.Warning("cached-rar-warmup nzo={NzoId} failed type={ErrorType}", jobId, error.GetType().Name);
            }
            finally
            {
                worker.Release();
            }
        });
    }

    internal static async Task<DavMultipartFile.FilePart[]?> CompleteAfterHealthAsync(
        Task health,
        CachedRarHeaderWarmup? warmup,
        CancellationToken ct,
        TimeSpan? postHealthEvidenceGrace = null)
    {
        try
        {
            await health.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return warmup?.Seal(takeResult: true, postHealthEvidenceGrace);
        }
        finally
        {
            warmup?.Dispose();
        }
    }

    private DavMultipartFile.FilePart[]? Seal(bool takeResult, TimeSpan? postHealthEvidenceGrace = null)
    {
        lock (_sync)
        {
            if (_sealed) return null;
            _sealed = true;
            var result = takeResult && !_cancellation.IsCancellationRequested ? _ready : null;
            _ready = null;

            // When health succeeds before warmup finishes, optionally let the
            // single worker continue briefly during post-health commit/poll/GET
            // so validated ranges keep landing in CachedRarHeaderEvidenceCache.
            if (takeResult
                && result is null
                && postHealthEvidenceGrace is { Ticks: > 0 } grace
                && !WorkerCompletion.IsCompleted
                && !_cancellation.IsCancellationRequested)
            {
                _callerCancellation.Dispose();
                RegisterPostHealthTail(_worker, _cancellation);
                try { _cancellation.CancelAfter(grace); }
                catch (ObjectDisposedException) { }
                CleanupCompletion = AwaitDetachedTailCleanupAsync();
                Log.Information(
                    "cached-rar-warmup nzo={NzoId} healthBoundary={Success} applied={Applied} " +
                    "validatedPrefixes={ValidatedPrefixes} detachedGraceMs={GraceMs}",
                    _jobId, takeResult, false, _validatedPrefixes(), (int)grace.TotalMilliseconds);
                return null;
            }

            // Cancellation callbacks and worker cleanup may still be running.
            // Neither their completion nor token disposal belongs on import's
            // critical path; the observer retains the source until both exit.
            CleanupCompletion = CancelAndCleanupAsync();
            Log.Information("cached-rar-warmup nzo={NzoId} healthBoundary={Success} applied={Applied} validatedPrefixes={ValidatedPrefixes}",
                _jobId, takeResult, result is not null, _validatedPrefixes());
            return result;
        }
    }

    private async Task AwaitDetachedTailCleanupAsync()
    {
        try
        {
            await WorkerCompletion.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Log.Warning("cached-rar-warmup nzo={NzoId} detached-cleanup-failed type={ErrorType}",
                _jobId, error.GetType().Name);
        }
        finally
        {
            UnregisterPostHealthTail(_worker, _cancellation);
            _sigtermCancellation.Dispose();
            _cancellation.Dispose();
        }
    }

    private async Task CancelAndCleanupAsync()
    {
        try
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
            await WorkerCompletion.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Log.Warning("cached-rar-warmup nzo={NzoId} cleanup-failed type={ErrorType}",
                _jobId, error.GetType().Name);
            // A callback failure must not dispose resources under active work.
            try { await WorkerCompletion.ConfigureAwait(false); }
            catch { /* Worker faults are observed here as well. */ }
        }
        finally
        {
            _callerCancellation.Dispose();
            _sigtermCancellation.Dispose();
            _cancellation.Dispose();
        }
    }

    private static void RegisterPostHealthTail(SemaphoreSlim worker, CancellationTokenSource cts)
    {
        var slot = PostHealthTails.GetOrCreateValue(worker);
        lock (slot.Gate) slot.ActiveTail = cts;
    }

    private static void UnregisterPostHealthTail(SemaphoreSlim worker, CancellationTokenSource cts)
    {
        if (!PostHealthTails.TryGetValue(worker, out var slot)) return;
        lock (slot.Gate)
        {
            if (ReferenceEquals(slot.ActiveTail, cts))
                slot.ActiveTail = null;
        }
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose() => Seal(takeResult: false);
}
