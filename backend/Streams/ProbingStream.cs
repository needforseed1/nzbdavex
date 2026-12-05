namespace NzbWebDAV.Streams;

/// <summary>
/// This class wraps an underlying stream and exposes a method to
/// probe whether the stream is empty or not, without changing the
/// position of the stream. It does this by reading a single byte
/// and buffering it in memory to relay during future Read requests.
/// </summary>
/// <param name="stream">The underlying stream to probe.</param>
public class ProbingStream(Stream stream) : Stream
{
    private bool? _isEmpty;
    private byte? _probeByte;
    private bool _disposed;

    public async Task<bool> IsEmptyAsync(CancellationToken cancellationToken = default)
    {
        if (_isEmpty.HasValue)
            return _isEmpty.Value;

        var buffer = new byte[1];
        var bytesRead = await stream.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);

        if (bytesRead == 0)
        {
            _isEmpty = true;
        }
        else
        {
            _isEmpty = false;
            _probeByte = buffer[0];
        }

        return _isEmpty.Value;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0) return 0;

        if (!_isEmpty.HasValue)
        {
            var read = stream.Read(buffer, offset, count);
            _isEmpty = read == 0;
            return read;
        }

        if (_probeByte.HasValue)
        {
            var b = _probeByte.Value;
            buffer[offset] = b;
            _probeByte = null;
            if (count == 1) return 1;
            try
            {
                var read = stream.Read(buffer, offset + 1, count - 1);
                return 1 + read;
            }
            catch
            {
                _probeByte = b;
                throw;
            }
        }

        return stream.Read(buffer, offset, count);
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        if (count == 0) return 0;

        if (!_isEmpty.HasValue)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            _isEmpty = read == 0;
            return read;
        }

        if (_probeByte.HasValue)
        {
            var b = _probeByte.Value;
            buffer[offset] = b;
            _probeByte = null;
            if (count == 1) return 1;
            try
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset + 1, count - 1), cancellationToken).ConfigureAwait(false);
                return 1 + read;
            }
            catch
            {
                _probeByte = b;
                throw;
            }
        }

        return await stream.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;

        if (!_isEmpty.HasValue)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            _isEmpty = read == 0;
            return read;
        }

        if (_probeByte.HasValue)
        {
            var b = _probeByte.Value;
            buffer.Span[0] = b;
            _probeByte = null;
            if (buffer.Length == 1) return 1;
            try
            {
                var read = await stream.ReadAsync(buffer[1..], cancellationToken).ConfigureAwait(false);
                return 1 + read;
            }
            catch
            {
                _probeByte = b;
                throw;
            }
        }

        return await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override void Flush() => stream.Flush();

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (_probeByte.HasValue && origin == SeekOrigin.Current)
            offset = checked(offset - 1);
        _probeByte = null;
        return stream.Seek(offset, origin);
    }

    public override void SetLength(long value) => stream.SetLength(value);
    public override void Write(byte[] buffer, int offset, int count) => stream.Write(buffer, offset, count);

    public override bool CanRead => stream.CanRead;
    public override bool CanSeek => stream.CanSeek;
    public override bool CanWrite => stream.CanWrite;
    public override long Length => stream.Length;

    public override long Position
    {
        get => stream.Position - (_probeByte.HasValue ? 1 : 0);
        set
        {
            _probeByte = null;
            stream.Position = value;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        stream.Dispose();
        _disposed = true;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await stream.DisposeAsync().ConfigureAwait(false);
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}