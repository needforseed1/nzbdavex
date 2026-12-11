using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Streams;

namespace NzbWebDAV.Queue.NestedRarExpansion;

// Seekable read-only view of an assembled inner RAR volume backed by its
// ordered outer RAR fragments. Seeks are purely logical (O(1), zero NNTP I/O),
// and sequential header reads are served through a small buffer so SharpCompress's
// byte/short/int reads do not trigger repeated NzbFileStream seeks.
internal sealed class VirtualInnerVolumeStream : Stream
{
    private const int DefaultBufferSize = 16 * 1024;

    private readonly IReadOnlyList<OuterFragment> _fragments;
    private readonly INntpClient _usenetClient;
    private readonly long _length;
    private readonly byte[] _buffer;

    private long _position;
    private long _bufferStart;
    private int _bufferLength;
    private int _activeFragmentIndex = -1;
    private NzbFileStream? _activeStream;
    private long _activeStreamVirtualPos;
    private bool _disposed;

    public VirtualInnerVolumeStream(
        IReadOnlyList<OuterFragment> fragments,
        INntpClient usenetClient,
        int bufferSize = DefaultBufferSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bufferSize);
        _fragments = fragments;
        _usenetClient = usenetClient;
        _length = fragments.Count == 0 ? 0 : fragments[^1].VirtualByteRange.EndExclusive;
        _buffer = new byte[bufferSize];
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(_length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        ArgumentOutOfRangeException.ThrowIfNegative(target);
        _position = target;
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty || _position >= _length)
            return 0;

        if (_bufferLength > 0 &&
            _position >= _bufferStart &&
            _position < _bufferStart + _bufferLength)
        {
            var offsetInBuffer = (int)(_position - _bufferStart);
            var available = _bufferLength - offsetInBuffer;
            var toCopy = Math.Min(buffer.Length, available);
            _buffer.AsSpan(offsetInBuffer, toCopy).CopyTo(buffer.Span);
            _position += toCopy;
            return toCopy;
        }

        var fragmentIndex = FindFragmentIndex(_position);
        if (fragmentIndex < 0)
            return 0;

        var fragment = _fragments[fragmentIndex];
        var fragmentRemaining = fragment.VirtualByteRange.EndExclusive - _position;
        if (fragmentRemaining <= 0)
            return 0;

        var outerOffset = checked(
            fragment.OuterByteRange.StartInclusive +
            (_position - fragment.VirtualByteRange.StartInclusive));

        if (_activeFragmentIndex != fragmentIndex || _activeStream is null)
        {
            await CloseActiveStreamAsync().ConfigureAwait(false);
            _activeStream = _usenetClient.GetFileStream(fragment.NzbFile, fragment.OuterPartSize, readAheadBytes: 0);
            _activeStream.ThrowOnMissingArticle = true;
            _activeFragmentIndex = fragmentIndex;
            _activeStream.Seek(outerOffset, SeekOrigin.Begin);
            _activeStreamVirtualPos = _position;
        }
        else if (_activeStreamVirtualPos != _position)
        {
            _activeStream.Seek(outerOffset, SeekOrigin.Begin);
            _activeStreamVirtualPos = _position;
        }

        var toFetch = (int)Math.Min(_buffer.Length, fragmentRemaining);
        var totalBuffered = 0;
        while (totalBuffered < toFetch)
        {
            var read = await _activeStream
                .ReadAsync(_buffer.AsMemory(totalBuffered, toFetch - totalBuffered), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            totalBuffered += read;
            _activeStreamVirtualPos += read;
        }

        if (totalBuffered == 0)
        {
            _bufferLength = 0;
            return 0;
        }

        _bufferStart = _position;
        _bufferLength = totalBuffered;

        var toReturn = Math.Min(buffer.Length, totalBuffered);
        _buffer.AsSpan(0, toReturn).CopyTo(buffer.Span);
        _position += toReturn;
        return toReturn;
    }

    private int FindFragmentIndex(long position)
    {
        var lo = 0;
        var hi = _fragments.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var range = _fragments[mid].VirtualByteRange;
            if (position < range.StartInclusive)
                hi = mid - 1;
            else if (position >= range.EndExclusive)
                lo = mid + 1;
            else
                return mid;
        }

        return -1;
    }

    private async ValueTask CloseActiveStreamAsync()
    {
        if (_activeStream is not null)
        {
            await _activeStream.DisposeAsync().ConfigureAwait(false);
            _activeStream = null;
        }

        _activeFragmentIndex = -1;
        _activeStreamVirtualPos = 0;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            _activeStream?.Dispose();
            _activeStream = null;
            _activeFragmentIndex = -1;
        }

        _disposed = true;
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await CloseActiveStreamAsync().ConfigureAwait(false);
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
