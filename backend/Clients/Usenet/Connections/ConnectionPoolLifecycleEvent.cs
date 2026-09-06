namespace NzbWebDAV.Clients.Usenet.Connections;

/// <summary>
/// A socket lifecycle transition, excluding routine acquisition and return.
/// Creation completion describes the factory finishing, before the pool publishes
/// the socket. Counts are a concurrent snapshot, not a transaction history.
/// </summary>
public sealed record ConnectionPoolLifecycleEvent(
    string Event,
    string Reason,
    int Live,
    int Idle,
    int Active,
    int Pending,
    int InFlight,
    int EffectiveMax,
    double? ElapsedMs = null,
    Guid? SessionId = null,
    Guid? RequestId = null,
    int? ConnectionId = null,
    string? ErrorType = null,
    long? CreationId = null);
