using System.Diagnostics;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Queue.FileProcessors;
using Serilog;

namespace NzbWebDAV.Services;

// Speculation owns no network or persistence capability. The queue takes a
// complete result once, after full verification, without joining the worker.
internal sealed class CachedRarHeaderWarmup : IDisposable
{
    private static readonly SemaphoreSlim GlobalWorker = new(1, 1);
    private readonly object _sync = new();
    private readonly CancellationTokenSource _cancellation;
    private readonly Guid _jobId;
    private readonly Func<int> _validatedPrefixes;
    private DavMultipartFile.FilePart[]? _ready;
    private bool _sealed;

    internal Task WorkerCompletion { get; }
    internal Task CleanupCompletion { get; private set; } = Task.CompletedTask;

    internal static CachedRarHeaderWarmup? TryStart(
        LazyRarProcessor.Result? result, Task? health, CancellationToken ct, Guid jobId)
    {
        // Internal experiment switch, deliberately absent from the settings UI.
        var enabled = Environment.GetEnvironmentVariable("NZBDAV_CACHED_RAR_HEADER_WARMUP") != "0";
        if (result is null)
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
        if (reason is null && !worker.Wait(0)) reason = "busy";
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

    private CachedRarHeaderWarmup(
        Task health,
        Func<CancellationToken, Task<CachedRarHeaderParser.Outcome>> build,
        CancellationToken ct,
        Guid jobId,
        SemaphoreSlim worker,
        Func<int>? validatedPrefixes)
    {
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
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
        Task health, CachedRarHeaderWarmup? warmup, CancellationToken ct)
    {
        try
        {
            await health.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return warmup?.Seal(takeResult: true);
        }
        finally
        {
            warmup?.Dispose();
        }
    }

    private DavMultipartFile.FilePart[]? Seal(bool takeResult)
    {
        lock (_sync)
        {
            if (_sealed) return null;
            _sealed = true;
            var result = takeResult && !_cancellation.IsCancellationRequested ? _ready : null;
            _ready = null;
            // Cancellation callbacks and worker cleanup may still be running.
            // Neither their completion nor token disposal belongs on import's
            // critical path; the observer retains the source until both exit.
            CleanupCompletion = CancelAndCleanupAsync();
            Log.Information("cached-rar-warmup nzo={NzoId} healthBoundary={Success} applied={Applied} validatedPrefixes={ValidatedPrefixes}",
                _jobId, takeResult, result is not null, _validatedPrefixes());
            return result;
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
            _cancellation.Dispose();
        }
    }

    public void Dispose() => Seal(takeResult: false);
}
