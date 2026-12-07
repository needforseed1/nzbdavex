using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models.Nzb;
using Serilog;
using UsenetSharp.Models;

namespace NzbWebDAV.Services;

public class PlaybackFastVerifier
{
    private static readonly TimeSpan DefaultSegmentTimeout = TimeSpan.FromSeconds(15);

    private readonly INntpClient _usenetClient;
    private readonly StatTrustTracker? _statTrustTracker;

    public PlaybackFastVerifier(
        UsenetStreamingClient usenetClient,
        StatTrustTracker? statTrustTracker = null)
        : this((INntpClient)usenetClient, statTrustTracker)
    {
    }

    internal PlaybackFastVerifier(INntpClient usenetClient, StatTrustTracker? statTrustTracker = null)
    {
        _usenetClient = usenetClient;
        _statTrustTracker = statTrustTracker;
    }

    public async Task<VerifyOutcome> VerifyAsync(
        Stream nzbStream, string mode, int sampleCount, CancellationToken ct, TimeSpan? segmentTimeout = null)
    {
        if (mode == "none") return new VerifyOutcome(Verdict.Available, null);

        NzbDocument nzb;
        try
        {
            nzb = await NzbDocument.LoadAsync(nzbStream).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Debug("Fast-verify: NZB parse failed: {Message}", e.Message);
            return new VerifyOutcome(Verdict.Dead, null);
        }

        var samples = PickSampleSegments(nzb, Math.Max(1, sampleCount));
        if (samples.Count == 0) return new VerifyOutcome(Verdict.Dead, null);

        var attribution = new MultiProviderNntpClient.ResponderAttribution();
        MultiProviderNntpClient.AttributionContext.Value = attribution;

        var timeout = segmentTimeout ?? DefaultSegmentTimeout;
        using var checks = ContextualCancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = samples.Select(s => CheckSegmentAsync(s, mode, timeout, checks.Token)).ToList();
        var pending = tasks.ToList();
        var timedOut = false;
        try
        {
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(finished);
                var verdict = await finished.ConfigureAwait(false);
                if (verdict == Verdict.Dead)
                {
                    // A confirmed miss decides this candidate. Release its other
                    // sample checks so the next candidate can use those connections.
                    await checks.CancelAsync().ConfigureAwait(false);
                    return new VerifyOutcome(Verdict.Dead, attribution.Host);
                }
                timedOut |= verdict == Verdict.Timeout;
            }
        }
        catch (OperationCanceledException)
        {
            return new VerifyOutcome(Verdict.Timeout, attribution.Host);
        }
        finally
        {
            // CheckSegmentAsync observes cancellation even if an underlying
            // transport is slow to stop, and owns its eventual cleanup.
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        if (timedOut)
            return new VerifyOutcome(Verdict.Timeout, attribution.Host);
        return new VerifyOutcome(Verdict.Available, attribution.Host);
    }

    private async Task<Verdict> CheckSegmentAsync(string messageId, string mode, TimeSpan timeout, CancellationToken ct)
    {
        var timeoutCts = ContextualCancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var work = CheckSegmentCoreAsync(messageId, mode, timeoutCts.Token);
        try
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(timeout, delayCts.Token);
            var winner = await Task.WhenAny(work, delay).ConfigureAwait(false);
            if (winner != work)
            {
                ct.ThrowIfCancellationRequested();
                Log.Debug("Fast-verify timed out after {Timeout:n0}s on {Segment}", timeout.TotalSeconds, messageId);
                return Verdict.Timeout;
            }
            delayCts.Cancel();
            return await work.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            Log.Debug("Fast-verify timed out after {Timeout:n0}s on {Segment}", timeout.TotalSeconds, messageId);
            return Verdict.Timeout;
        }
        catch (UsenetArticleNotFoundException e) when (e.SegmentId == messageId)
        {
            return Verdict.Dead;
        }
        catch (Exception e) when (!e.IsCancellationException())
        {
            Log.Debug("Fast-verify errored on {Segment}: {Message}", messageId, e.Message);
            return Verdict.Timeout;
        }
        finally
        {
            _ = work.ContinueWith(static (t, s) =>
            {
                _ = t.Exception;
                ((IDisposable)s!).Dispose();
            }, timeoutCts, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task<Verdict> CheckSegmentCoreAsync(string messageId, string mode, CancellationToken ct)
    {
        if (mode == "body")
        {
            var resp = await _usenetClient.DecodedBodyAsync(messageId, ct).ConfigureAwait(false);
            if (resp.ResponseType != UsenetResponseType.ArticleRetrievedBodyFollows)
                return Verdict.Dead;

            await using var body = resp.Stream;
            await body.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
            return Verdict.Available;
        }

        var stat = await _usenetClient.StatAsync(messageId, ct).ConfigureAwait(false);
        if (stat.ResponseType != UsenetResponseType.ArticleExists)
            return Verdict.Dead;

        // If the provider that answered STAT=223 is currently marked STAT-untrusted,
        // verify this sample segment with a real BODY fetch before trusting it.
        var responderHost = MultiProviderNntpClient.AttributionContext.Value?.Host;
        if (_statTrustTracker is not null &&
            responderHost is not null &&
            _statTrustTracker.IsStatUntrusted(responderHost))
        {
            var resp = await _usenetClient.DecodedBodyAsync(messageId, ct).ConfigureAwait(false);
            if (resp.ResponseType != UsenetResponseType.ArticleRetrievedBodyFollows)
                return Verdict.Dead;

            await using var body = resp.Stream;
            await body.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
        }

        return Verdict.Available;
    }

    public readonly record struct VerifyOutcome(Verdict Verdict, string? ResponderHost);

    private static List<string> PickSampleSegments(NzbDocument nzb, int sampleCount)
    {
        var dataFile = nzb.Files
            .Where(f => f.Segments.Count > 0 && !IsPar2(f))
            .OrderByDescending(f => f.GetTotalYencodedSize())
            .FirstOrDefault();
        var anyFile = dataFile ?? nzb.Files
            .Where(f => f.Segments.Count > 0)
            .OrderByDescending(f => f.GetTotalYencodedSize())
            .FirstOrDefault();
        if (anyFile is null) return new List<string>();

        var segs = anyFile.Segments;
        var n = Math.Min(sampleCount, segs.Count);
        if (n <= 1) return new List<string> { segs[0].MessageId };

        var indices = new SortedSet<int>();
        for (var i = 0; i < n; i++)
        {
            var idx = (int)Math.Round(i * (segs.Count - 1) / (double)(n - 1));
            indices.Add(idx);
        }
        return indices.Select(i => segs[i].MessageId).ToList();
    }

    private static bool IsPar2(NzbFile file)
    {
        var name = file.GetSubjectFileName();
        if (!string.IsNullOrEmpty(name) && name.EndsWith(".par2", StringComparison.OrdinalIgnoreCase))
            return true;
        return file.Subject.Contains(".par2", StringComparison.OrdinalIgnoreCase);
    }

    public enum Verdict
    {
        Available,
        Dead,
        Timeout,
    }
}
