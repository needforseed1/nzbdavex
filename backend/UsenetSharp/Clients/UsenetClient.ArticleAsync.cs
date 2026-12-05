using System.IO.Pipelines;
using System.Text;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;

namespace UsenetSharp.Clients;

public partial class UsenetClient
{
    private const int StreamingPipePauseThreshold = 64 * 1024;
    private const int StreamingPipeResumeThreshold = 32 * 1024;

    public Task<UsenetArticleResponse> ArticleAsync(SegmentId segmentId, CancellationToken cancellationToken)
    {
        return ArticleAsync(segmentId, null, cancellationToken);
    }

    public async Task<UsenetArticleResponse> ArticleAsync
    (
        SegmentId segmentId,
        Action<ArticleBodyResult>? onConnectionReadyAgain,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await _commandLock.WaitAsync(cancellationToken);
        }
        catch
        {
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved);
            throw;
        }

        var isReadBodyToPipeAsyncStarted = false;
        var operationCts = CreateOperationCts(cancellationToken);
        var operationToken = operationCts.Token;

        try
        {
            ThrowIfUnhealthy();
            ThrowIfNotConnected();

            // Send ARTICLE command with message-id
            await WriteLineAsync($"ARTICLE <{segmentId}>".AsMemory(), operationToken);
            var response = await ReadLineAsync(operationToken);
            var responseCode = ParseResponseCode(response);

            // Article retrieved - head and body follow
            if (responseCode == (int)UsenetResponseType.ArticleRetrievedHeadAndBodyFollow)
            {
                // Parse headers
                var (headers, terminatedByDot) = await ParseArticleHeadersAsync(operationToken, stopAtBlankLine: true);
                if (terminatedByDot)
                {
                    return new UsenetArticleResponse
                    {
                        SegmentId = segmentId,
                        ResponseCode = responseCode,
                        ResponseMessage = response!,
                        ArticleHeaders = headers,
                        Stream = new MemoryStream(Array.Empty<byte>(), writable: false),
                    };
                }

                // Create a pipe for streaming the body data
                var pipe = new Pipe(new PipeOptions(
                    pauseWriterThreshold: StreamingPipePauseThreshold,
                    resumeWriterThreshold: StreamingPipeResumeThreshold,
                    useSynchronizationContext: false
                ));

                // Start background task to read the body and write to pipe
                isReadBodyToPipeAsyncStarted = true;
                _ = ReadBodyToPipeAsync(pipe.Writer, operationToken, (articleBodyResult, failure) =>
                {
                    try
                    {
                        pipe.Writer.Complete(failure);
                        ReleaseCommandLockSafe();
                    }
                    finally
                    {
                        try { onConnectionReadyAgain?.Invoke(articleBodyResult); }
                        finally { operationCts.Dispose(); }
                    }
                });

                // Return immediately with the stream and headers
                return new UsenetArticleResponse
                {
                    SegmentId = segmentId,
                    ResponseCode = responseCode,
                    ResponseMessage = response!,
                    ArticleHeaders = headers,
                    Stream = pipe.Reader.AsStream(),
                };
            }

            return new UsenetArticleResponse()
            {
                ResponseCode = responseCode,
                ResponseMessage = response!,
                SegmentId = segmentId,
                Stream = null,
                ArticleHeaders = null
            };
        }
        finally
        {
            if (!isReadBodyToPipeAsyncStarted)
            {
                try
                {
                    operationCts.Dispose();
                    ReleaseCommandLockSafe();
                }
                finally
                {
                    onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved);
                }
            }
        }
    }

    private async Task<(UsenetArticleHeader Headers, bool TerminatedByDot)> ParseArticleHeadersAsync(
        CancellationToken cancellationToken,
        bool stopAtBlankLine)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? currentHeaderName = null;
        var currentHeaderValue = new StringBuilder();
        var terminatedByDot = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await ReadLineAsync(cancellationToken);

            if (line == null)
            {
                throw new UsenetProtocolException("Invalid NNTP response: missing article headers.");
            }

            if (line == ".")
            {
                if (currentHeaderName != null)
                {
                    headers[currentHeaderName] = currentHeaderValue.ToString().Trim();
                }

                terminatedByDot = true;
                break;
            }

            if (string.IsNullOrEmpty(line))
            {
                if (stopAtBlankLine)
                {
                    // Empty line signals end of headers before ARTICLE body
                    if (currentHeaderName != null)
                    {
                        headers[currentHeaderName] = currentHeaderValue.ToString().Trim();
                    }

                    break;
                }

                // In HEAD responses, continue until the NNTP "." terminator so no
                // unread lines remain on the socket.
                continue;
            }

            // Check if this is a continuation line (starts with whitespace)
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                // Append to current header value
                if (currentHeaderName != null)
                {
                    currentHeaderValue.Append(' ');
                    currentHeaderValue.Append(line.Trim());
                }
            }
            else
            {
                // Save the previous header if any
                if (currentHeaderName != null)
                {
                    headers[currentHeaderName] = currentHeaderValue.ToString().Trim();
                }

                // Parse new header: "Name: Value"
                var colonIndex = line.IndexOf(':');
                if (colonIndex > 0)
                {
                    currentHeaderName = line.Substring(0, colonIndex).Trim();
                    currentHeaderValue.Clear();

                    // Get value after colon
                    if (colonIndex + 1 < line.Length)
                    {
                        currentHeaderValue.Append(line.Substring(colonIndex + 1).Trim());
                    }
                }
            }
        }

        return (new UsenetArticleHeader
        {
            Headers = headers
        }, terminatedByDot);
    }
}
