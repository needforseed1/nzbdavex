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
    private async Task<Stream> GetWebdavItem(GetWebdavItemRequest request)
    {
        var item = await store.GetItemAsync(request.Item, HttpContext.RequestAborted).ConfigureAwait(false);
        if (item is null) throw new BadHttpRequestException("The file does not exist.");
        if (item is IStoreCollection) throw new BadHttpRequestException("The file does not exist.");

        // disable compression to keep Content-Length intact for clients that need seeking
        Response.Headers["Content-Encoding"] = "identity";

        // handle par2 preview
        if (Path.GetExtension(item.Name).ToLower() == ".par2" && configManager.IsPreviewPar2FilesEnabled())
            return await GetPar2PreviewStream(item).ConfigureAwait(false);

        if (TryApplyHeadMetadata(item, request, HttpContext)) return Stream.Null;

        // get the file stream and set the file-size in header
        var stream = await item.GetReadableStreamAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        try
        {
            var fileSize = stream.Length;

            var idFile = item as DatabaseStoreIdFile;

            if (idFile?.HistoryItemId is { } hid)
                HttpContext.Items["historyItemId"] = hid;

            // Now that the real filename + size are known, update the active-read
            // entry so the UI shows the human-readable name instead of the .ids GUID.
            var displayName = idFile?.FriendlyName ?? item.Name;
            HttpContext.Items["playbackFileName"] = displayName;
            if (HttpContext.Items["readSessionId"] is Guid sid)
            {
                activeReadRegistry.UpdateInfo(sid, displayName, fileSize);
                activeReadRegistry.UpdateContentIds(sid, idFile?.DavItemId, idFile?.HistoryItemId);
            }

            // set the content-type and content-disposition headers
            Response.Headers["Content-Type"] = GetContentType(item.Name);
            Response.Headers["Content-Disposition"] = GetContentDisposition(item.Name, request.ShouldDownload);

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
        IStoreItem item, GetWebdavItemRequest request, HttpContext context)
    {
        if (!HttpMethods.IsHead(context.Request.Method) || item is not BaseStoreItem file)
            return false;

        context.Response.ContentLength = file.FileSize;
        context.Response.Headers.ContentType = GetContentType(item.Name);
        context.Response.Headers.ContentDisposition = GetContentDisposition(item.Name, request.ShouldDownload);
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
            var sessionId = TrackReadSession(request.Item);
            HttpContext.Items["readSessionId"] = sessionId;
            await HandlePlaybackRequestAsync(request, sessionId).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            Response.StatusCode = 401;
        }
    }

    private async Task HandlePlaybackRequestAsync(
        GetWebdavItemRequest request,
        Guid sessionId)
    {
        var requestedRange = Request.Headers.Range.FirstOrDefault();
        var diagnostics = new PlaybackRequestDiagnostics(
            sessionId,
            request.Item,
            Path.GetFileName(request.Item),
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
        try
        {
            await using var response = await GetWebdavItem(request).ConfigureAwait(false);
            var effectiveStart = (long)(HttpContext.Items["effectiveRangeStart"] ?? 0L);
            diagnostics.MarkStreamOpened(
                (string?)HttpContext.Items["playbackFileName"] ?? Path.GetFileName(request.Item),
                TryGetLength(response),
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
                    cancellationToken: HttpContext.RequestAborted)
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
                sessionId, e.Offset, e.StalledMs, Path.GetFileName(request.Item));
        }
        catch (Exception exception)
        {
            terminalException = exception;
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
            if (HttpContext.Items["historyItemId"] is not Guid historyItemId) return;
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

    private Guid TrackReadSession(string itemPath)
    {
        // Provisional name from the URL path. GetWebdavItem replaces it with
        // item.Name (the real human-readable filename) once the store lookup runs.
        var fileName = Path.GetFileName(itemPath);
        // See GetAndHeadHandlerPatch: the socket peer is the proxy, not the viewer.
        var clientKey = $"{ClientAddressUtil.Resolve(HttpContext)}|{Request.Headers.UserAgent}";
        return activeReadRegistry.GetOrCreate(itemPath, clientKey, fileName, fileSize: null);
    }

    [HttpHead]
    public async Task HandleHeadRequest()
    {
        try
        {
            HttpContext.Items["configManager"] = configManager;
            var request = new GetWebdavItemRequest(HttpContext);
            await using var response = await GetWebdavItem(request).ConfigureAwait(false);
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
        return new MemoryStream(Encoding.UTF8.GetBytes(fileDescriptors.ToIndentedJson()));
    }
}
