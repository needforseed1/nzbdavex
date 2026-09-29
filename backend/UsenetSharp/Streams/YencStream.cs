using System.Buffers;
using System.Text;
using RapidYencSharp;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;

namespace UsenetSharp.Streams;

/// <summary>
/// A high-performance read-only stream that decodes yEnc-encoded content from an inner stream.
/// Uses chunked buffered reading and zero-allocation Span-based decoding.
/// </summary>
public class YencStream : FastReadOnlyNonSeekableStream
{
    private readonly Stream _innerStream;

    // Header state
    private bool _headersRead;
    private UsenetYencHeader? _yencHeaders;

    // Read buffer for chunked reading from stream (8KB chunks)
    private byte[]? _readBuffer;
    private int _readBufferPosition;
    private int _readBufferLength;

    // Decode buffer for decoded line data
    private byte[]? _decodeBuffer;
    private int _decodeBufferPosition;
    private int _decodeBufferLength;

    // Line assembly buffer for lines spanning chunk boundaries
    private byte[]? _lineAssemblyBuffer;
    private int _lineAssemblyLength;

    // Decoder state for tracking escape sequences across lines
    private RapidYencDecoderState? _decoderState;

    private bool _endReached;
    private YencPartTooShortException? _shortfall;

    // Completeness tracking. A body that decodes to fewer bytes than its part
    // declares is truncated, and accepting it would silently shift every later
    // byte of the file it belongs to.
    private long _decodedBytes;

    private TimeSpan? _readInactivityTimeout;

    private const int ReadBufferSize = 8192; // 8KB read chunks for efficient I/O
    private const int DecodeBufferSize = 512; // Typical yEnc line decodes to ~128 bytes
    private const int LineAssemblyBufferSize = 1024; // Max line length with overhead
    private const int MaxEncodedLineLength = 1024 * 1024;

    public YencStream(Stream innerStream)
    {
        _innerStream = innerStream ?? throw new ArgumentNullException(nameof(innerStream));
        _headersRead = false;
        _readBufferPosition = 0;
        _readBufferLength = 0;
        _decodeBufferPosition = 0;
        _decodeBufferLength = 0;
        _lineAssemblyLength = 0;
        _endReached = false;

        // Rent all buffers from ArrayPool for zero-allocation
        _readBuffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        _decodeBuffer = ArrayPool<byte>.Shared.Rent(DecodeBufferSize);
        _lineAssemblyBuffer = ArrayPool<byte>.Shared.Rent(LineAssemblyBufferSize);
    }

    /// <summary>
    /// Requires the byte source to keep delivering. Each read of the inner stream
    /// gets its own window, so a slow but moving transfer is never interrupted —
    /// only silence is. Arm before the first read.
    /// </summary>
    public virtual void ArmReadInactivityWatchdog(TimeSpan inactivity) =>
        _readInactivityTimeout = inactivity;

    /// <summary>
    /// Bytes decoded so far. Reflects what arrived from the byte source, which a
    /// caller reading into a large buffer cannot infer from its own read count.
    /// </summary>
    public virtual long DecodedBytes => _decodedBytes;

    /// <summary>
    /// Gets the yEnc headers from the stream. If headers haven't been read yet, reads and parses them asynchronously.
    /// </summary>
    public virtual async ValueTask<UsenetYencHeader?> GetYencHeadersAsync(CancellationToken cancellationToken = default)
    {
        if (!_headersRead)
        {
            await ParseHeadersAsync(cancellationToken);
            _headersRead = true;
        }

        return _yencHeaders;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // Parse headers on first read
        if (!_headersRead)
        {
            await ParseHeadersAsync(cancellationToken);
            _headersRead = true;
        }

        if (_endReached && _decodeBufferPosition >= _decodeBufferLength)
        {
            if (_shortfall is not null) throw _shortfall;
            return 0; // End of stream
        }

        int totalRead = 0;

        while (totalRead < buffer.Length && !_endReached)
        {
            // Serve from decode buffer if we have leftover data
            if (_decodeBufferPosition < _decodeBufferLength)
            {
                int bytesToCopy = Math.Min(buffer.Length - totalRead, _decodeBufferLength - _decodeBufferPosition);
                _decodeBuffer.AsSpan(_decodeBufferPosition, bytesToCopy).CopyTo(buffer.Span.Slice(totalRead));
                _decodeBufferPosition += bytesToCopy;
                totalRead += bytesToCopy;
            }
            else
            {
                // Need to decode next line
                var lineMemory = await ReadNextLineAsync(cancellationToken);

                if (lineMemory.Length == 0)
                {
                    _endReached = true;
                    RecordShortfall(trailerReceived: false);
                    break;
                }

                var lineSpan = lineMemory.Span;

                // Check for =yend marker
                if (StartsWithYEnd(lineSpan))
                {
                    _endReached = true;
                    RecordShortfall(trailerReceived: true);
                    break;
                }

                int remainingBufferSpace = buffer.Length - totalRead;

                // RapidYenc requires the destination to be at least as large as the
                // encoded input, even though the decoded result is usually smaller.
                if (remainingBufferSpace >= lineSpan.Length)
                {
                    // Decode directly to caller's buffer - ZERO COPY!
                    int decodedLength = YencDecoder.DecodeEx(
                        lineSpan, buffer.Span.Slice(totalRead), ref _decoderState, isRaw: false);
                    totalRead += decodedLength;
                    _decodedBytes += decodedLength;
                }
                else
                {
                    // Not enough space - decode to intermediate buffer and copy what fits
                    EnsureDecodeBufferCapacity(lineSpan.Length);
                    int decodedLength = YencDecoder.DecodeEx(lineSpan, _decodeBuffer, ref _decoderState, isRaw: false);
                    _decodeBufferPosition = 0;
                    _decodeBufferLength = decodedLength;
                    _decodedBytes += decodedLength;
                    // Next iteration will copy from decode buffer
                }
            }
        }

        // Hand over the bytes decoded in this call before reporting a short
        // part, so the caller keeps every byte the article delivered.
        if (totalRead == 0 && _shortfall is not null) throw _shortfall;
        return totalRead;
    }

    /// <summary>
    /// Reads the next line from the stream using buffered chunked reading.
    /// Handles lines spanning multiple read chunks efficiently.
    /// </summary>
    private async ValueTask<ReadOnlyMemory<byte>> ReadNextLineAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            // Ensure we have data in read buffer
            if (_readBufferPosition >= _readBufferLength)
            {
                bool hasMoreData = await FillReadBufferAsync(cancellationToken);
                if (!hasMoreData && _lineAssemblyLength == 0)
                {
                    return ReadOnlyMemory<byte>.Empty; // EOF
                }

                if (!hasMoreData)
                {
                    // Return partial line at EOF
                    var result = new ReadOnlyMemory<byte>(_lineAssemblyBuffer, 0, _lineAssemblyLength);
                    _lineAssemblyLength = 0;
                    return result;
                }
            }

            // Scan for line ending in current buffer
            var searchSpan = _readBuffer.AsSpan(_readBufferPosition, _readBufferLength - _readBufferPosition);
            int lfIndex = searchSpan.IndexOf((byte)'\n');

            if (lfIndex >= 0)
            {
                // Found complete line
                int lineEndPos = _readBufferPosition + lfIndex;
                int lineStartPos = _readBufferPosition;

                // Check for CRLF vs LF
                int lineLength = lfIndex;
                if (lfIndex > 0 && searchSpan[lfIndex - 1] == (byte)'\r')
                {
                    lineLength--; // Exclude CR
                }

                _readBufferPosition = lineEndPos + 1; // Move past LF

                // If we have a partial line in assembly buffer, combine them
                if (_lineAssemblyLength > 0)
                {
                    EnsureLineAssemblyCapacity(_lineAssemblyLength + lineLength);
                    searchSpan.Slice(0, lineLength).CopyTo(_lineAssemblyBuffer.AsSpan(_lineAssemblyLength));
                    int totalLength = _lineAssemblyLength + lineLength;
                    _lineAssemblyLength = 0;
                    return new ReadOnlyMemory<byte>(_lineAssemblyBuffer, 0, totalLength);
                }
                else
                {
                    // Return line directly from read buffer
                    return new ReadOnlyMemory<byte>(_readBuffer, lineStartPos, lineLength);
                }
            }
            else
            {
                // No line ending in current buffer - save to assembly buffer and read more
                int remainingLength = _readBufferLength - _readBufferPosition;
                EnsureLineAssemblyCapacity(_lineAssemblyLength + remainingLength);
                searchSpan.CopyTo(_lineAssemblyBuffer.AsSpan(_lineAssemblyLength));
                _lineAssemblyLength += remainingLength;
                _readBufferPosition = _readBufferLength; // Consumed entire buffer

                // Continue loop to read more data
            }
        }
    }

    /// <summary>
    /// Fills the read buffer with data from the inner stream.
    /// Returns true if data was read, false if EOF.
    /// </summary>
    private async ValueTask<bool> FillReadBufferAsync(CancellationToken cancellationToken)
    {
        _readBufferPosition = 0;
        _readBufferLength = _readInactivityTimeout is null
            ? await _innerStream.ReadAsync(_readBuffer.AsMemory(0, ReadBufferSize), cancellationToken)
            : await FillWithInactivityDeadlineAsync(_readInactivityTimeout.Value, cancellationToken);
        return _readBufferLength > 0;
    }

    private async ValueTask<int> FillWithInactivityDeadlineAsync(
        TimeSpan inactivity,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(inactivity);
        try
        {
            return await _innerStream.ReadAsync(_readBuffer.AsMemory(0, ReadBufferSize), deadline.Token);
        }
        catch (OperationCanceledException e) when (
            deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ReadInactivityTimeoutException(
                $"The stream delivered no bytes for {inactivity.TotalSeconds:0.###} seconds.", e);
        }
    }

    private async Task ParseHeadersAsync(CancellationToken cancellationToken)
    {
        string? ybeginLine = null;
        string? ypartLine = null;

        // Read lines until we find =ybegin (skip empty lines that may appear before it)
        while (true)
        {
            var lineMemory = await ReadNextLineAsync(cancellationToken);

            if (lineMemory.Length == 0)
            {
                // Distinguish between empty line and EOF
                // If buffer is exhausted (length is 0), we've hit EOF
                if (_readBufferLength == 0)
                {
                    throw new InvalidDataException("Reached end of stream without finding =ybegin header");
                }

                // Empty line - skip it
                continue;
            }

            var lineSpan = lineMemory.Span;
            if (StartsWithYBegin(lineSpan))
            {
                ybeginLine = Encoding.Latin1.GetString(lineSpan);
                break;
            }
        }

        // Check if next line is =ypart or encoded data
        var nextLineMemory = await ReadNextLineAsync(cancellationToken);
        if (nextLineMemory.Length > 0)
        {
            var nextLineSpan = nextLineMemory.Span;

            if (StartsWithYPart(nextLineSpan))
            {
                ypartLine = Encoding.Latin1.GetString(nextLineSpan);
                // Next line will be encoded data, ReadAsync will handle it
            }
            else if (StartsWithYEnd(nextLineSpan))
            {
                // An article whose trailer follows its header carries no data.
                _endReached = true;
            }
            else
            {
                // This is the first encoded data line - decode it now
                EnsureDecodeBufferCapacity(nextLineSpan.Length);
                int decodedLength = YencDecoder.DecodeEx(nextLineSpan, _decodeBuffer!, ref _decoderState, isRaw: false);
                _decodeBufferPosition = 0;
                _decodeBufferLength = decodedLength;
                _decodedBytes += decodedLength;
            }
        }

        _yencHeaders = ParseYencHeaders(ybeginLine, ypartLine);
    }

    /// <summary>
    /// Records a body that ended short; the read after its last bytes reports
    /// it. Only under-runs are treated as errors: a part that decodes to more
    /// than its declared size cannot be truncated, so an over-run is left to
    /// the caller rather than failing the download.
    /// </summary>
    private void RecordShortfall(bool trailerReceived)
    {
        // A missing =yend is deliberately not an error. Real articles reach EOF
        // without one often enough — observed on ngPost-posted parts that had
        // already delivered every declared byte — and rejecting those sends a
        // complete segment down the retry path to be zero-filled, which is the
        // corruption this guard exists to prevent. Short delivery is the signal
        // that actually means truncation.
        var declared = _yencHeaders?.PartSize ?? 0;
        if (declared > 0 && _decodedBytes < declared)
            _shortfall = new YencPartTooShortException(_decodedBytes, declared, trailerReceived);
    }

    private void EnsureDecodeBufferCapacity(int required)
    {
        if (_decodeBuffer!.Length >= required) return;
        if (required > MaxEncodedLineLength)
            throw new InvalidDataException($"Encoded yEnc line exceeds {MaxEncodedLineLength} bytes.");

        var replacement = ArrayPool<byte>.Shared.Rent(required);
        ArrayPool<byte>.Shared.Return(_decodeBuffer);
        _decodeBuffer = replacement;
    }

    private void EnsureLineAssemblyCapacity(int required)
    {
        if (_lineAssemblyBuffer!.Length >= required) return;
        if (required > MaxEncodedLineLength)
            throw new InvalidDataException($"Encoded yEnc line exceeds {MaxEncodedLineLength} bytes.");

        var replacement = ArrayPool<byte>.Shared.Rent(required);
        _lineAssemblyBuffer.AsSpan(0, _lineAssemblyLength).CopyTo(replacement);
        ArrayPool<byte>.Shared.Return(_lineAssemblyBuffer);
        _lineAssemblyBuffer = replacement;
    }

    private static bool StartsWithYBegin(ReadOnlySpan<byte> line) =>
        line.Length >= 7 && line.Slice(0, 7).SequenceEqual("=ybegin"u8);

    private static bool StartsWithYPart(ReadOnlySpan<byte> line) =>
        line.Length >= 6 && line.Slice(0, 6).SequenceEqual("=ypart"u8);

    private static bool StartsWithYEnd(ReadOnlySpan<byte> line) =>
        line.Length >= 5 && line.Slice(0, 5).SequenceEqual("=yend"u8);

    private static UsenetYencHeader ParseYencHeaders(string ybeginLine, string? ypartLine)
    {
        // Parse =ybegin line
        // Format: =ybegin part=123 total=123 line=123 size=123 name=filename.bin
        var ybeginParts = ybeginLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        int lineLength = 128; // default
        long fileSize = 0;
        string fileName = string.Empty;
        int partNumber = 0;
        int totalParts = 0;

        foreach (var part in ybeginParts.Skip(1)) // Skip "=ybegin"
        {
            var keyValue = part.Split('=', 2);
            if (keyValue.Length == 2)
            {
                var key = keyValue[0];
                var value = keyValue[1];

                switch (key)
                {
                    case "line":
                        int.TryParse(value, out lineLength);
                        break;
                    case "size":
                        long.TryParse(value, out fileSize);
                        break;
                    case "name":
                        fileName = value;
                        break;
                    case "part":
                        int.TryParse(value, out partNumber);
                        break;
                    case "total":
                        int.TryParse(value, out totalParts);
                        break;
                }
            }
        }

        // Parse =ypart line if present
        // Format: =ypart begin=1 end=123456
        long partSize = fileSize;
        long partOffset = 0;

        if (ypartLine != null)
        {
            var ypartParts = ypartLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            long partBegin = 0;
            long partEnd = 0;

            foreach (var part in ypartParts.Skip(1)) // Skip "=ypart"
            {
                var keyValue = part.Split('=', 2);
                if (keyValue.Length == 2)
                {
                    var key = keyValue[0];
                    var value = keyValue[1];

                    switch (key)
                    {
                        case "begin":
                            long.TryParse(value, out partBegin);
                            break;
                        case "end":
                            long.TryParse(value, out partEnd);
                            break;
                    }
                }
            }

            partOffset = partBegin - 1; // yEnc uses 1-based indexing
            partSize = partEnd - partBegin + 1;
        }

        return new UsenetYencHeader
        {
            FileName = fileName,
            FileSize = fileSize,
            LineLength = lineLength,
            PartNumber = partNumber,
            TotalParts = totalParts,
            PartSize = partSize,
            PartOffset = partOffset
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Return all buffers to ArrayPool
            if (_readBuffer != null)
            {
                ArrayPool<byte>.Shared.Return(_readBuffer);
                _readBuffer = null;
            }

            if (_decodeBuffer != null)
            {
                ArrayPool<byte>.Shared.Return(_decodeBuffer);
                _decodeBuffer = null;
            }

            if (_lineAssemblyBuffer != null)
            {
                ArrayPool<byte>.Shared.Return(_lineAssemblyBuffer);
                _lineAssemblyBuffer = null;
            }

            // Dispose the inner stream
            _innerStream?.Dispose();
        }

        base.Dispose(disposing);
    }
}
