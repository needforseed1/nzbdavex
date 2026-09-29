namespace NzbWebDAV.Clients.Usenet.Contexts;

/// <summary>
/// Carries the caller's token onto a provider attempt token, so the provider
/// can tell its own attempt deadline apart from the caller giving up.
/// </summary>
internal sealed record ProviderAttemptCallerContext(CancellationToken CallerToken);
