using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.ExceptionServices;
using System.Text;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;

namespace UsenetSharp.Clients;

public partial class UsenetClient
{
    public Task<UsenetBodyResponse> BodyAsync(SegmentId segmentId, CancellationToken cancellationToken)
    {
        return BodyAsync(segmentId, null, cancellationToken);
    }

    public async Task<UsenetBodyResponse> BodyAsync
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

            // Send BODY command with message-id
            await WriteLineAsync($"BODY <{segmentId}>".AsMemory(), operationToken);
            var response = await ReadLineAsync(operationToken);
            var responseCode = ParseResponseCode(response);

            // Article retrieved - body follows
            if (responseCode == (int)UsenetResponseType.ArticleRetrievedBodyFollows)
            {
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
                        // Complete with the failure so the reader sees a fault instead of
                        // an ordinary EOF. A silent EOF would hand the caller a truncated
                        // body that looks successful, shifting every later byte of the file.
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
                return new UsenetBodyResponse
                {
                    SegmentId = segmentId,
                    ResponseCode = responseCode,
                    ResponseMessage = response!,
                    Stream = pipe.Reader.AsStream(),
                };
            }

            return new UsenetBodyResponse()
            {
                ResponseCode = responseCode,
                ResponseMessage = response!,
                SegmentId = segmentId,
                Stream = null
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

    private const int PipeFlushThreshold = 16 * 1024;

    private async Task ReadBodyToPipeAsync(
        PipeWriter writer,
        CancellationToken cancellationToken,
        Action<ArticleBodyResult, Exception?> onFinally)
    {
        var completed = false;
        Exception? failure = null;
        CancellationTokenSource? readCts = null;
        try
        {
            if (_reader == null)
            {
                failure = new UsenetNotConnectedException(
                    "The connection was closed before its body could be read.");
                return;
            }

            readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var shouldWrite = true;
            var unflushedBytes = 0;

            // Read lines until we encounter the termination sequence (single dot on a line)
            while (!cancellationToken.IsCancellationRequested)
            {
                if (readCts.IsCancellationRequested)
                {
                    readCts.Dispose();
                    readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                }

                if (!shouldWrite)
                {
                    // A prefix consumer has closed its pipe. The command lock is
                    // still held, so no subsequent response can be in flight.
                    await DrainArticleAsync(_reader, readCts, cancellationToken).ConfigureAwait(false);
                    completed = true;
                    break;
                }

                string? line;
                var lineTask = _reader.ReadLineAsync(readCts.Token);
                if (lineTask.IsCompleted)
                {
                    line = lineTask.GetAwaiter().GetResult();
                }
                else
                {
                    // Push any buffered lines downstream before waiting on the network
                    // so headers and slow trickles never stall behind batching.
                    if (shouldWrite && unflushedBytes > 0)
                    {
                        var preWaitFlush = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                        unflushedBytes = 0;
                        if (preWaitFlush.IsCompleted || preWaitFlush.IsCanceled)
                            shouldWrite = false;
                    }

                    readCts.CancelAfter(DefaultIoTimeout);
                    try
                    {
                        line = await lineTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (
                        readCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException("Timeout reading from NNTP stream.");
                    }
                    finally
                    {
                        readCts.CancelAfter(Timeout.InfiniteTimeSpan);
                    }
                }

                if (line == null)
                {
                    // The server closed the socket before sending the terminating
                    // dot, so whatever reached the pipe is an incomplete body.
                    failure = new UsenetProtocolException(
                        "The connection ended before the article body was complete.");
                    break;
                }

                // Check for NNTP termination sequence (single dot)
                if (line == ".")
                {
                    if (shouldWrite && unflushedBytes > 0)
                    {
                        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                        unflushedBytes = 0;
                    }
                    completed = true;
                    break;
                }

                if (!shouldWrite) continue;

                // NNTP escaping: Lines starting with ".." should have the first dot removed
                // Use ReadOnlySpan to avoid string allocation from Substring
                ReadOnlySpan<char> lineSpan = line.AsSpan();
                if (lineSpan.Length >= 2 && lineSpan[0] == '.' && lineSpan[1] == '.')
                {
                    lineSpan = lineSpan.Slice(1);
                }

                // Write the line to the pipe using Latin1 to preserve byte values 0-255
                var byteCount = Encoding.Latin1.GetByteCount(lineSpan) + 2; // +2 for CRLF
                var span = writer.GetSpan(byteCount);
                var written = Encoding.Latin1.GetBytes(lineSpan, span);
                span[written++] = (byte)'\r';
                span[written++] = (byte)'\n';
                writer.Advance(written);
                unflushedBytes += written;

                // Flush in 16 KiB batches (and before network waits above) instead of
                // waking the pipe reader on every 128-byte yEnc line. Local pipe
                // backpressure still waits on cancellation rather than tripping a 10s
                // network timeout.
                if (unflushedBytes >= PipeFlushThreshold)
                {
                    var result = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                    unflushedBytes = 0;
                    if (result.IsCompleted || result.IsCanceled)
                    {
                        shouldWrite = false;
                    }
                }
            }

            if (!completed && failure == null)
                failure = new OperationCanceledException(
                    "The article body was cancelled before it was complete.", cancellationToken);
        }
        catch (Exception e)
        {
            failure = e;
            lock (this)
            {
                _backgroundException = ExceptionDispatchInfo.Capture(e);
            }
        }
        finally
        {
            readCts?.Dispose();
            onFinally.Invoke(
                completed ? ArticleBodyResult.Retrieved : ArticleBodyResult.NotRetrieved,
                completed ? null : failure);
        }
    }

    // Start at a line boundary. Scan chunks instead of allocating a string
    // for each discarded yEnc line. Preserve the per-read inactivity limit.
    internal static async Task DrainArticleAsync(
        StreamReader reader, CancellationTokenSource deadline, CancellationToken ct)
    {
        var buffer = ArrayPool<char>.Shared.Rent(16 * 1024);
        try
        {
            // Count characters matching the terminator, or -1 for a data line.
            var matched = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                deadline.CancelAfter(DefaultIoTimeout);
                int read;
                try
                {
                    read = await reader.ReadAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
                {
                    throw new TimeoutException("Timeout draining NNTP article.");
                }
                finally
                {
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                }

                if (read == 0)
                    throw new UsenetProtocolException("Connection closed while draining NNTP article.");
                var remaining = buffer.AsSpan(0, read);
                while (!remaining.IsEmpty)
                {
                    var newline = remaining.IndexOf('\n');
                    var line = newline < 0 ? remaining : remaining[..newline];
                    if (matched >= 0)
                        matched = ".\r".AsSpan(matched).StartsWith(line) ? matched + line.Length : -1;
                    if (newline < 0) break;
                    remaining = remaining[(newline + 1)..];
                    if (matched is 1 or 2)
                    {
                        if (!remaining.IsEmpty)
                            throw new UsenetProtocolException("Unexpected data after NNTP article terminator.");
                        return;
                    }
                    matched = 0;
                }
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
}
