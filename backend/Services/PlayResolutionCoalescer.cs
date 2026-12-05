using System.Collections.Concurrent;

namespace NzbWebDAV.Services;

public class PlayResolutionCoalescer
{
    private readonly ConcurrentDictionary<string, Lease> _inFlight = new();

    public Lease Acquire(string groupKey)
    {
        while (true)
        {
            var mine = new Lease(this, groupKey);
            var existing = _inFlight.GetOrAdd(groupKey, mine);
            if (ReferenceEquals(existing, mine))
                return mine;
            if (!existing.IsCompleted)
                return existing.AsFollower();
            _inFlight.TryRemove(new KeyValuePair<string, Lease>(groupKey, existing));
        }
    }

    public sealed class Lease
    {
        private readonly PlayResolutionCoalescer _owner;
        private readonly string _key;
        private readonly TaskCompletionSource<Guid?> _tcs;
        private readonly CancellationTokenSource _sharedCts;
        private readonly Lease _leader;
        private int _activeParticipants;
        private int _disposed;

        internal Lease(PlayResolutionCoalescer owner, string key)
        {
            _owner = owner;
            _key = key;
            _tcs = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _sharedCts = new CancellationTokenSource();
            _leader = this;
            _activeParticipants = 0;
            IsLeader = true;
        }

        private Lease(Lease leader)
        {
            _owner = leader._owner;
            _key = leader._key;
            _tcs = leader._tcs;
            _sharedCts = leader._sharedCts;
            _leader = leader;
            IsLeader = false;
        }

        public bool IsLeader { get; }
        public CancellationToken SharedCancellationToken => _sharedCts.Token;
        internal bool IsCompleted => _tcs.Task.IsCompleted;
        internal Lease AsFollower() => new(this);

        /// <summary>
        /// Registers a caller's cancellation token as an active participant in the
        /// shared resolution. The leader's shared cancellation token only fires once
        /// every registered participant (leader and all followers) has cancelled or left.
        /// </summary>
        public IDisposable AttachParticipant(CancellationToken participantCt)
        {
            if (Volatile.Read(ref _leader._disposed) != 0 || IsCompleted)
                return NoopDisposable.Instance;

            Interlocked.Increment(ref _leader._activeParticipants);
            var registration = new ParticipantRegistration(_leader);
            if (participantCt.CanBeCanceled)
            {
                registration.Attach(participantCt.Register(
                    static state => ((ParticipantRegistration)state!).Release(),
                    registration));
            }
            return registration;
        }

        public async Task<Guid?> WaitAsync(CancellationToken ct)
        {
            using var participant = AttachParticipant(ct);
            return await _tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        public void Publish(Guid? nzoId)
        {
            if (!IsLeader) return;
            _owner._inFlight.TryRemove(new KeyValuePair<string, Lease>(_key, this));
            _tcs.TrySetResult(nzoId);
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _sharedCts.Dispose();
        }

        private void ReleaseParticipant()
        {
            if (Interlocked.Decrement(ref _activeParticipants) > 0) return;
            if (Volatile.Read(ref _disposed) != 0 || IsCompleted) return;
            try
            {
                _sharedCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Leader already finished and disposed _sharedCts.
            }
        }

        private sealed class ParticipantRegistration(Lease leader) : IDisposable
        {
            private int _released;
            private CancellationTokenRegistration _ctReg;

            public void Attach(CancellationTokenRegistration ctReg) => _ctReg = ctReg;

            public void Release()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                    leader.ReleaseParticipant();
            }

            public void Dispose()
            {
                _ctReg.Dispose();
                Release();
            }
        }

        private sealed class NoopDisposable : IDisposable
        {
            public static readonly NoopDisposable Instance = new();
            public void Dispose() { }
        }
    }
}
