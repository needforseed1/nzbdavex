using Microsoft.AspNetCore.Http;
using NWebDav.Server;
using NWebDav.Server.Handlers;
using NWebDav.Server.Helpers;
using NWebDav.Server.Props;
using NWebDav.Server.Stores;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Services;
using NzbWebDAV.Utils;
using Serilog;

namespace NzbWebDAV.WebDav.Base;

/// <summary>
/// Implementation of the GET and HEAD method.
/// </summary>
/// <remarks>
/// The specification of the WebDAV GET and HEAD methods for collections
/// can be found in the
/// <see href="http://www.webdav.org/specs/rfc2518.html#rfc.section.8.4">
/// WebDAV specification
/// </see>.
/// </remarks>
public class GetAndHeadHandlerPatch : IRequestHandler
{
    private readonly IStore _store;
    private readonly ProviderUsageTracker _providerUsageTracker;
    private readonly ActiveReadRegistry _activeReadRegistry;
    private readonly ConfigManager _configManager;
    private readonly PlaybackSessionStats _playbackSessionStats;

    public GetAndHeadHandlerPatch(
        IStore store,
        ProviderUsageTracker providerUsageTracker,
        ActiveReadRegistry activeReadRegistry,
        ConfigManager configManager,
        PlaybackSessionStats playbackSessionStats)
    {
        _store = store;
        _providerUsageTracker = providerUsageTracker;
        _activeReadRegistry = activeReadRegistry;
        _configManager = configManager;
        _playbackSessionStats = playbackSessionStats;
    }
    
    /// <summary>
    /// Handle a GET or HEAD request.
    /// </summary>
    /// <param name="httpContext">
    /// The HTTP context of the request.
    /// </param>
    /// <returns>
    /// A task that represents the asynchronous GET or HEAD operation. The
    /// task will always return <see langword="true"/> upon completion.
    /// </returns>
    public async Task<bool> HandleRequestAsync(HttpContext httpContext)
    {
        // Obtain request and response
        var request = httpContext.Request;
        var response = httpContext.Response;

        // Determine if we are invoked as HEAD
        var isHeadRequest = request.Method == HttpMethods.Head;

        // Obtain the WebDAV collection
        var entry = await _store.GetItemAsync(request.GetUri(), httpContext.RequestAborted).ConfigureAwait(false);
        if (entry == null)
        {
            // Set status to not found
            response.SetStatus(DavStatusCode.NotFound);
            return true;
        }

        // ETag might be used for a conditional request
        string? etag = null;

        // Add non-expensive headers based on properties
        var propertyManager = entry.PropertyManager;
        if (propertyManager != null)
        {
            // Add Last-Modified header
            var lastModifiedUtc = (string?)await propertyManager.GetPropertyAsync(entry, DavGetLastModified<IStoreItem>.PropertyName, true, httpContext.RequestAborted).ConfigureAwait(false);
            if (lastModifiedUtc != null)
                response.Headers.LastModified = lastModifiedUtc;

            // Add ETag
            etag = (string?)await propertyManager.GetPropertyAsync(entry, DavGetEtag<IStoreItem>.PropertyName, true, httpContext.RequestAborted).ConfigureAwait(false);
            if (etag != null)
                response.Headers.ETag = etag;

            // Add type
            var contentType = (string?)await propertyManager.GetPropertyAsync(entry, DavGetContentType<IStoreItem>.PropertyName, true, httpContext.RequestAborted).ConfigureAwait(false);
            if (contentType != null)
                response.ContentType = contentType;

            // Add language
            var contentLanguage = (string?)await propertyManager.GetPropertyAsync(entry, DavGetContentLanguage<IStoreItem>.PropertyName, true, httpContext.RequestAborted).ConfigureAwait(false);
            if (contentLanguage != null)
                response.Headers.ContentLanguage = contentLanguage;
        }

        // Conditional requests and HEAD only need stored metadata. Opening a
        // multipart stream can resolve RAR volumes (including every encrypted
        // volume), even though neither response will consume its content.
        long? knownFileSize = null;
        if (entry is BaseStoreItem file)
        {
            if (etag != null && request.Headers.IfNoneMatch == etag)
            {
                response.SetStatus(DavStatusCode.NotModified);
                return true;
            }

            knownFileSize = TryGetKnownFileSize(file);
            if (isHeadRequest && knownFileSize.HasValue)
            {
                response.Headers.AcceptRanges = "bytes";
                response.ContentLength = knownFileSize.Value;
                response.SetStatus(DavStatusCode.Ok);
                return true;
            }
        }

        var range = HttpByteRange.Parse(request, etag, response.Headers.LastModified.ToString());
        var playbackPath = request.GetUri().AbsolutePath;
        var (contentDavItemId, contentHistoryItemId, contentFriendlyName) =
            NzbWebDAV.WebDav.StoreItemContentIdentity.Resolve(entry);
        var playbackFileName = contentFriendlyName
            ?? (!string.IsNullOrEmpty(entry.Name)
                ? entry.Name
                : System.IO.Path.GetFileName(playbackPath));
        Guid? sessionId = null;
        PlaybackRequestDiagnostics? diagnostics = null;
        if (!isHeadRequest)
        {
            // Resolved, not the socket peer: viewers reach playback through a
            // local proxy, so the peer is the same loopback address for all of
            // them and would collapse every device into one session.
            var clientAddress = ClientAddressUtil.Resolve(httpContext);
            var clientKey = $"{clientAddress}|{request.Headers.UserAgent}";
            sessionId = _activeReadRegistry.GetOrCreate(
                playbackPath, clientKey, playbackFileName, fileSize: knownFileSize);
            _activeReadRegistry.MarkRequestStarted(
                sessionId.Value,
                clientAddress,
                request.Headers.UserAgent.ToString());
            _activeReadRegistry.UpdateContentIds(
                sessionId.Value,
                contentDavItemId,
                contentHistoryItemId);
            diagnostics = new PlaybackRequestDiagnostics(
                sessionId.Value,
                playbackPath,
                playbackFileName,
                request.Headers.Range.FirstOrDefault(),
                range?.Start ?? 0,
                sessionStats: _playbackSessionStats);
        }

        using var usageScope = sessionId.HasValue
            ? _providerUsageTracker.BeginScope(sessionId.Value)
            : null;
        using var byteCapture = sessionId.HasValue
            ? _providerUsageTracker.BeginByteCapture()
            : null;
        using var readSessionScope = sessionId.HasValue
            ? MultiProviderNntpClient.BeginReadSessionScope(sessionId.Value)
            : null;
        using var diagnosticScope = diagnostics is not null
            ? PlaybackDiagnosticContext.Begin(diagnostics)
            : null;

        var reason = "completed";
        var endReason = ReadSession.EndReasonCode.Completed;
        Exception? terminalException = null;
        try
        {
            // Stream construction stays inside the scopes so buffered
            // background segment tasks inherit this playback session.
            var stream = await entry.GetReadableStreamAsync(httpContext.RequestAborted)
                .ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                if (stream != Stream.Null)
                {
                    var streamLength = TryGetLength(stream);
                    if (sessionId.HasValue)
                        _activeReadRegistry.UpdateInfo(
                            sessionId.Value,
                            playbackFileName,
                            streamLength);

                    response.SetStatus(DavStatusCode.Ok);

                    if (etag != null && request.Headers.IfNoneMatch == etag)
                    {
                        response.SetStatus(DavStatusCode.NotModified);
                        return true;
                    }

                    var effectiveRangeStart = 0L;
                    long? effectiveRangeEnd = null;
                    try
                    {
                        if (stream.CanSeek)
                        {
                            response.Headers.AcceptRanges = "bytes";
                            var length = stream.Length;

                            if (range is { } requestedRange)
                            {
                                if (!requestedRange.TryResolve(length, out var start, out var end))
                                {
                                    response.Headers.ContentRange = $"bytes */{stream.Length}";
                                    response.ContentLength = 0;
                                    response.SetStatus((DavStatusCode)416);
                                    return true;
                                }

                                if (length > 0)
                                {
                                    effectiveRangeStart = start;
                                    effectiveRangeEnd = end;
                                    length = end - start + 1;
                                    response.Headers.ContentRange = $"bytes {start}-{end}/{stream.Length}";
                                    response.SetStatus(DavStatusCode.PartialContent);
                                }
                            }

                            response.ContentLength = length;
                        }
                    }
                    catch (NotSupportedException)
                    {
                        // If the content length is not supported, skip it.
                    }

                    diagnostics?.MarkStreamOpened(playbackFileName, streamLength, effectiveRangeStart);
                    if (!isHeadRequest && diagnostics is not null && sessionId.HasValue)
                    {
                        if (stream is NzbWebDAV.Streams.IPlaybackRangeHintStream rangeHint
                            && response.ContentLength is { } expectedContentLength)
                        {
                            rangeHint.SetReadBudget(expectedContentLength);
                        }
                        await PlaybackTransferPump.CopyAsync(
                                stream,
                                response.Body,
                                diagnostics,
                                effectiveRangeStart,
                                effectiveRangeEnd,
                                seekSource: true,
                                onBytesServed: (bytes, position) =>
                                    _activeReadRegistry.Touch(sessionId.Value, bytes, position),
                                onSourceError: null,
                                cancellationToken: httpContext.RequestAborted,
                                expectedLength: response.ContentLength)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    response.SetStatus(DavStatusCode.NoContent);
                }
            }

            return true;
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            reason = "client-abort";
            endReason = ReadSession.EndReasonCode.Aborted;
            throw;
        }
        // The client stopped reading and never returned. Recorded as an abort
        // because that is what it is from the viewer's side — the stream was
        // abandoned, not failed — but logged with its own reason so the cause
        // is not mistaken for a source problem.
        catch (DownstreamStalledException e)
        {
            reason = "client-gone";
            endReason = ReadSession.EndReasonCode.Aborted;
            Log.Warning(
                "playback-session session={SessionId} stage=client-gone offset={Offset} " +
                "stalledMs={StalledMs} file={File}",
                sessionId, e.Offset, e.StalledMs, playbackFileName);
            httpContext.Abort();
            return true;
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
            if (sessionId.HasValue && diagnostics is not null)
            {
                _activeReadRegistry.MarkRequestEnded(sessionId.Value, endReason);
                CompletePlaybackDiagnostics(diagnostics, reason, terminalException);
            }
        }
    }

    private void CompletePlaybackDiagnostics(
        PlaybackRequestDiagnostics diagnostics,
        string reason,
        Exception? terminalException)
    {
        var usage = ProviderUsageTracker.ToDisplayHosts(
            _providerUsageTracker.Snapshot(diagnostics.SessionId),
            _configManager.GetUsenetProviderConfig().Providers);
        var providerSummary = usage.Count == 0
            ? "none"
            : string.Join(
                ',',
                usage.OrderByDescending(x => x.Value)
                    .Select(x => $"{x.Key}:{x.Value}"));
        var bytesFetched = _providerUsageTracker
            .SnapshotBytes(diagnostics.SessionId)
            .Values
            .Sum();
        diagnostics.Complete(
            reason,
            providerSummary,
            bytesFetched,
            _providerUsageTracker.GetFailoverSaves(diagnostics.SessionId),
            terminalException);
    }

    private static bool ContainsTimeout(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is TimeoutException)
                return true;
        return false;
    }

    private static long? TryGetKnownFileSize(BaseStoreItem file)
    {
        try
        {
            return file.FileSize;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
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
}
