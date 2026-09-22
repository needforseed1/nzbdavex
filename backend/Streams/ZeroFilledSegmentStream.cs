using NzbWebDAV.Services;
using Serilog;
using UsenetSharp.Streams;

namespace NzbWebDAV.Streams;

/// <summary>
/// Missing content is evidence of playback damage only once consumed. Merely
/// buffering this segment, or discarding it on a seek, reports no damage.
/// </summary>
internal sealed class ZeroFilledSegmentStream(
    long length,
    string segmentId,
    PlaybackRequestDiagnostics? diagnostics,
    Exception? exception = null) : FastReadOnlyNonSeekableStream
{
    private long _position;
    private bool _reportedSegment;
    private bool _disposed;

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var read = (int)Math.Min(buffer.Length, length - _position);
        if (read == 0) return ValueTask.FromResult(0);

        buffer.Span[..read].Clear();
        _position += read;
        PlaybackZeroFillScope.Record(ReportConsumed, read);
        return ValueTask.FromResult(read);
    }

    private void ReportConsumed(int bytes)
    {
        if (diagnostics is not null)
            diagnostics.RecordZeroFill(segmentId, bytes, exception, isNewSegment: !_reportedSegment);
        else if (!_reportedSegment)
            Log.Warning(exception,
                "Article {SegmentId} unavailable. Serving zero-filled bytes to keep playback alive.", segmentId);
        _reportedSegment = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _disposed = true;
        base.Dispose(disposing);
    }
}
