using System.Diagnostics;
using NzbWebDAV.Services.Metrics;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Streams;

/// <summary>
/// Wraps a YencStream and attributes every byte read back to the provider that
/// served it. The inner stream still performs the real decode work; this class
/// just observes the byte count on each Read and forwards it to
/// ProviderBytesTracker so per-provider download volume can be aggregated.
/// </summary>
public sealed class CountingYencStream : YencStream
{
    private readonly YencStream _inner;
    private readonly ProviderBytesTracker _tracker;
    private readonly string _host;
    private readonly Action<int>? _onBytesRead;
    private long _bytes;
    private long _activeReadTicks;
    private int _disposed;

    public CountingYencStream(
        YencStream inner,
        ProviderBytesTracker tracker,
        string host,
        Action<int>? onBytesRead = null) : base(Null)
    {
        _inner = inner;
        _tracker = tracker;
        _host = host;
        _onBytesRead = onBytesRead;
    }

    public override ValueTask<UsenetYencHeader?> GetYencHeadersAsync(CancellationToken cancellationToken = default)
        => _inner.GetYencHeadersAsync(cancellationToken);

    public override void ArmReadInactivityWatchdog(TimeSpan inactivity) =>
        _inner.ArmReadInactivityWatchdog(inactivity);

    public override long DecodedBytes => _inner.DecodedBytes;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var start = Stopwatch.GetTimestamp();
        var n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _activeReadTicks += Stopwatch.GetTimestamp() - start;
        if (n > 0)
        {
            _tracker.Add(_host, n);
            _onBytesRead?.Invoke(n);
            _bytes += n;
        }
        return n;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            if (_bytes > 0 && _activeReadTicks > 0)
            {
                var activeMs = _activeReadTicks * 1000.0 / Stopwatch.Frequency;
                _tracker.RecordSegmentThroughput(_host, _bytes, activeMs);
            }

            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
