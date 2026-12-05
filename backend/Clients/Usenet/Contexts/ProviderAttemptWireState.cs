namespace NzbWebDAV.Clients.Usenet.Contexts;

/// <summary>
/// Tells a playback attempt whether its command has reached the provider. A
/// caller that leaves before dispatch cancels the attempt outright and the
/// unused socket stays in sync. Once the command is on the wire, cancelling
/// would leave an unread response on the socket, so the attempt is allowed a
/// short grace to finish instead.
/// </summary>
internal sealed class ProviderAttemptWireState
{
    private const int Pending = 0;
    private const int OnWire = 1;
    private const int Abandoned = 2;

    private int _state;

    /// <summary>False when the caller already abandoned the attempt.</summary>
    public bool TryMarkOnWire() =>
        Interlocked.CompareExchange(ref _state, OnWire, Pending) != Abandoned;

    /// <summary>True when nothing was sent yet, so the attempt can stop now.</summary>
    public bool TryAbandonBeforeDispatch() =>
        Interlocked.CompareExchange(ref _state, Abandoned, Pending) != OnWire;

    /// <summary>Resets OnWire back to Pending before retrying on a fresh socket; returns false if already abandoned.</summary>
    public bool TryResetToPending() =>
        Interlocked.CompareExchange(ref _state, Pending, OnWire) != Abandoned;
}
