using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NWebDav.Server.Stores;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Par2Recovery;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using NzbWebDAV.WebDav;
using NzbWebDAV.WebDav.Base;

namespace NzbWebDAV.Api.Controllers.GetWebdavItem;

[ApiController]
[Route("view/{*path}")]
public class GetWebdavItemController(
    DatabaseStore store,
    ConfigManager configManager,
    ProviderUsageTracker providerUsageTracker,
    ActiveReadRegistry activeReadRegistry,
    CandidateNegativeCache negativeCache,
    PlaybackSessionStats playbackSessionStats
) : ControllerBase
{
    private async Task<Stream> GetWebdavItem(GetWebdavItemRequest request, IStoreItem item, string displayName)
    {
        // disable compression to keep Content-Length intact for clients that need seeking
        Response.Headers["Content-Encoding"] = "identity";

        if (TryApplyHeadMetadata(item, displayName, request, HttpContext)) return Stream.Null;

        // handle par2 preview
        if (Path.GetExtension(displayName).ToLowerInvariant() == ".par2" && configManager.IsPreviewPar2FilesEnabled())
            return await GetPar2PreviewStream(item).ConfigureAwait(false);

        // get the file stream and set the file-size in header
        var stream = await item.GetReadableStreamAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        try
        {
            var fileSize = stream.Length;
            HttpContext.Items["playbackFileSize"] = fileSize;

            if (HttpContext.Items["readSessionId"] is Guid sid)
                activeReadRegistry.UpdateInfo(sid, displayName, fileSize);

            // set the content-type and content-disposition headers
            Response.Headers["Content-Type"] = GetContentType(displayName);
            Response.Headers["Content-Disposition"] = GetContentDisposition(displayName, request.ShouldDownload);

            // disable compression to keep Content-Length intact for clients that need seeking
            Response.Headers["Content-Encoding"] = "identity";
            Response.Headers["Accept-Ranges"] = "bytes";

            return ApplyRange(request, stream, HttpContext);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool TryApplyHeadMetadata(
        IStoreItem item, string displayName, GetWebdavItemRequest request, HttpContext context)
    {
        if (!HttpMethods.IsHead(context.Request.Method) || item is not BaseStoreItem file)
            return false;
        if (TryGetKnownFileSize(file) is not { } fileSize)
            return false;

        context.Response.ContentLength = fileSize;
        context.Response.Headers.ContentType = GetContentType(displayName);
        context.Response.Headers.ContentDisposition = GetContentDisposition(displayName, request.ShouldDownload);
        context.Response.Headers.AcceptRanges = "bytes";
        return true;
    }

    internal static Stream ApplyRange(GetWebdavItemRequest request, Stream stream, HttpContext context)
    {
        var fileSize = stream.Length;
        var response = context.Response;
        context.Items["effectiveRangeStart"] = 0L;
        if (request.RangeStart is null && request.SuffixLength is null)
        {
            if (stream is IPlaybackRangeHintStream fullHint)
                fullHint.SetReadBudget(fileSize);
            response.ContentLength = fileSize;
            return stream;
        }

        var range = new HttpByteRange(request.RangeStart, request.RangeEnd, request.SuffixLength);
        if (!range.TryResolve(fileSize, out var start, out var end))
        {
            response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            response.Headers.ContentRange = $"bytes */{fileSize}";
            response.ContentLength = 0;
            return stream.LimitLength(0);
        }

        // Empty representations have no bytes to describe with Content-Range.
        if (fileSize == 0)
        {
            response.ContentLength = 0;
            return stream;
        }

        context.Items["effectiveRangeStart"] = start;
        var chunkSize = end - start + 1;
        stream.Seek(start, SeekOrigin.Begin);
        if (stream is IPlaybackRangeHintStream rangeHint)
            rangeHint.SetReadBudget(chunkSize);
        response.Headers.ContentRange = $"bytes {start}-{end}/{fileSize}";
        response.ContentLength = chunkSize;
        response.StatusCode = StatusCodes.Status206PartialContent;
        return stream.LimitLength(chunkSize);
    }

    [HttpGet]
    public async Task HandleRequest()
    {
        try
        {
            HttpContext.Items["configManager"] = configManager;
            var request = new GetWebdavItemRequest(HttpContext);
            var item = await store.GetItemAsync(request.Item, HttpContext.RequestAborted).ConfigureAwait(false);
            if (item is null || item is IStoreCollection)
            {
                Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var (davItemId, historyItemId, friendlyName) = StoreItemContentIdentity.Resolve(item);
            var displayName = friendlyName ?? item.Name;
            var knownFileSize = TryGetKnownFileSize(item);

            var sessionId = TrackReadSession(request.Item, displayName, knownFileSize);
            HttpContext.Items["readSessionId"] = sessionId;
            if (historyItemId is { } hid)
                HttpContext.Items["historyItemId"] = hid;
            HttpContext.Items["playbackFileName"] = displayName;
            activeReadRegistry.UpdateInfo(sessionId, displayName, knownFileSize);
            activeReadRegistry.UpdateContentIds(sessionId, davItemId, historyItemId);

            await HandlePlaybackRequestAsync(request, item, sessionId, displayName).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            Response.StatusCode = 401;
        }
    }

    private async Task HandlePlaybackRequestAsync(
        GetWebdavItemRequest request,
        IStoreItem item,
        Guid sessionId,
        string displayName)
    {
        var requestedRange = Request.Headers.Range.FirstOrDefault();
        var diagnostics = new PlaybackRequestDiagnostics(
            sessionId,
            request.Item,
            displayName,
            requestedRange,
            sessionStats: playbackSessionStats);
        activeReadRegistry.MarkRequestStarted(
            sessionId,
            ClientAddressUtil.Resolve(HttpContext),
            Request.Headers.UserAgent.ToString());

        using var usageScope = providerUsageTracker.BeginScope(sessionId);
        using var byteCapture = providerUsageTracker.BeginByteCapture();
        using var readSessionScope = MultiProviderNntpClient.BeginReadSessionScope(sessionId);
        using var diagnosticScope = PlaybackDiagnosticContext.Begin(diagnostics);

        var reason = "completed";
        var endReason = ReadSession.EndReasonCode.Completed;
        Exception? terminalException = null;
        var streamOpened = false;
        try
        {
            await using var response = await GetWebdavItem(request, item, displayName).ConfigureAwait(false);
            streamOpened = true;
            var effectiveStart = (long)(HttpContext.Items["effectiveRangeStart"] ?? 0L);
            var actualFileSize = HttpContext.Items["playbackFileSize"] as long? ?? TryGetLength(response);
            diagnostics.MarkStreamOpened(
                (string?)HttpContext.Items["playbackFileName"] ?? displayName,
                actualFileSize,
                effectiveStart);
            await PlaybackTransferPump.CopyAsync(
                    response,
                    Response.Body,
                    diagnostics,
                    effectiveStart,
                    endOffset: null,
                    seekSource: false,
                    onBytesServed: (bytes, position) =>
                        activeReadRegistry.Touch(sessionId, bytes, position),
                    onSourceError: OnSourceError,
                    cancellationToken: HttpContext.RequestAborted,
                    expectedLength: Response.ContentLength)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            reason = "client-abort";
            endReason = ReadSession.EndReasonCode.Aborted;
            throw;
        }
        // See GetAndHeadHandlerPatch: the client stopped reading and never came
        // back, so the request is abandoned rather than failed.
        catch (DownstreamStalledException e)
        {
            reason = "client-gone";
            endReason = ReadSession.EndReasonCode.Aborted;
            Serilog.Log.Warning(
                "playback-session session={SessionId} stage=client-gone offset={Offset} " +
                "stalledMs={StalledMs} file={File}",
                sessionId, e.Offset, e.StalledMs, displayName);
            HttpContext.Abort();
        }
        catch (Exception exception)
        {
            terminalException = exception;
            if (!streamOpened && exception is not OperationCanceledException)
                OnSourceError(exception, 0);
            if (ContainsTimeout(exception))
            {
                reason = "timeout";
                endReason = ReadSession.EndReasonCode.Timeout;
            }
            else
            {
                reason = "error";
                endReason = ReadSession.EndReasonCode.Error;
            }
            throw;
        }
        finally
        {
            activeReadRegistry.MarkRequestEnded(sessionId, endReason);
            CompletePlaybackDiagnostics(diagnostics, reason, terminalException);
        }

        return;

        void OnSourceError(Exception exception, long position)
        {
            if (negativeCache is null || HttpContext.Items["historyItemId"] is not Guid historyItemId) return;
            negativeCache.MarkHistoryItemBroken(historyItemId);
            Serilog.Log.Warning(
                "Mid-read failed at offset {Offset} for HistoryItem {HistoryItemId}: {Message}",
                position, historyItemId, exception.Message);
            PoisonFileNameAsync(historyItemId);
        }
    }

    private void CompletePlaybackDiagnostics(
        PlaybackRequestDiagnostics diagnostics,
        string reason,
        Exception? terminalException)
    {
        var usage = ProviderUsageTracker.ToDisplayHosts(
            providerUsageTracker.Snapshot(diagnostics.SessionId),
            configManager.GetUsenetProviderConfig().Providers);
        var providerSummary = usage.Count == 0
            ? "none"
            : string.Join(
                ',',
                usage.OrderByDescending(x => x.Value)
                    .Select(x => $"{x.Key}:{x.Value}"));
        var bytesFetched = providerUsageTracker
            .SnapshotBytes(diagnostics.SessionId)
            .Values
            .Sum();
        diagnostics.Complete(
            reason,
            providerSummary,
            bytesFetched,
            providerUsageTracker.GetFailoverSaves(diagnostics.SessionId),
            terminalException);
    }

    private static bool ContainsTimeout(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is TimeoutException)
                return true;
        return false;
    }

    private static long? TryGetLength(Stream stream)
    {
        if (!stream.CanSeek) return null;
        try
        {
            return stream.Length;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private void PoisonFileNameAsync(Guid historyItemId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await using var ctx = new DavDatabaseContext();
                var fileName = await ctx.HistoryItems.AsNoTracking()
                    .Where(h => h.Id == historyItemId)
                    .Select(h => h.FileName)
                    .FirstOrDefaultAsync().ConfigureAwait(false);
                if (!string.IsNullOrEmpty(fileName))
                    negativeCache.MarkFileNameBroken(fileName);
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "PoisonFileNameAsync for {HistoryItemId} failed", historyItemId);
            }
        });
    }

    private static long? TryGetKnownFileSize(IStoreItem item)
    {
        if (item is not BaseStoreItem file) return null;
        try
        {
            return file.FileSize;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private Guid TrackReadSession(string itemPath, string fileName, long? fileSize)
    {
        // See GetAndHeadHandlerPatch: the socket peer is the proxy, not the viewer.
        var clientKey = $"{ClientAddressUtil.Resolve(HttpContext)}|{Request.Headers.UserAgent}";
        return activeReadRegistry.GetOrCreate(itemPath, clientKey, fileName, fileSize);
    }

    [HttpHead]
    public async Task HandleHeadRequest()
    {
        try
        {
            HttpContext.Items["configManager"] = configManager;
            var request = new GetWebdavItemRequest(HttpContext);
            var item = await store.GetItemAsync(request.Item, HttpContext.RequestAborted).ConfigureAwait(false);
            if (item is null || item is IStoreCollection)
            {
                Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var (_, _, friendlyName) = StoreItemContentIdentity.Resolve(item);
            var displayName = friendlyName ?? item.Name;
            await using var response = await GetWebdavItem(request, item, displayName).ConfigureAwait(false);
            // HEAD: headers already set, body omitted
        }
        catch (UnauthorizedAccessException)
        {
            Response.StatusCode = 401;
        }
    }

    private static string GetContentType(string item)
    {
        if (item == "README") return "text/plain";
        var extension = Path.GetExtension(item).ToLower();
        // .mkv falls through to ContentTypeUtil → "video/x-matroska". The old
        // override returned "video/webm", but WebM only permits VP8/VP9 + Vorbis/Opus.
        // Releases using H.264/H.265 + AC3/DTS made strict players reject the
        // video stream while still decoding audio.
        return extension == ".rclonelink" ? "text/plain"
            : extension == ".nfo" ? "text/plain"
            : ContentTypeUtil.GetContentType(Path.GetFileName(item));
    }

    private static string GetContentDisposition(string filename, bool shouldDownload)
    {
        // Remove control characters (header safety)
        filename = new string(filename.Where(c => !char.IsControl(c)).ToArray());

        // ASCII fallback for legacy clients
        var chars = filename.Select(c => (c >= 32 && c <= 126 && c != '"' && c != '\\' && c != ';') ? c : '_');
        var ascii = new string(chars.ToArray());

        // RFC 5987 UTF-8 filename
        var utf8 = Uri.EscapeDataString(filename);

        // return
        var type = shouldDownload ? "attachment" : "inline";
        return $"{type}; filename=\"{ascii}\"; filename*=UTF-8''{utf8}";
    }

    private async Task<Stream> GetPar2PreviewStream(IStoreItem item)
    {
        Response.Headers.ContentType = "text/plain";
        await using var stream = await item.GetReadableStreamAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        var fileDescriptors = await Par2.ReadFileDescriptions(stream, HttpContext.RequestAborted).GetAllAsync()
            .ConfigureAwait(false);
        var bytes = Encoding.UTF8.GetBytes(fileDescriptors.ToIndentedJson());
        Response.ContentLength = bytes.Length;
        HttpContext.Items["playbackFileSize"] = (long)bytes.Length;
        return new MemoryStream(bytes);
    }
}
