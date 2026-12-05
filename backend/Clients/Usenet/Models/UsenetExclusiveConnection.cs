using UsenetSharp.Models;

namespace NzbWebDAV.Clients.Usenet.Models;

public readonly struct UsenetExclusiveConnection
{
    public UsenetExclusiveConnection(Action<ArticleBodyResult>? onConnectionReadyAgain)
        : this(onConnectionReadyAgain, null, null, null)
    {
    }

    internal UsenetExclusiveConnection(
        Action<ArticleBodyResult>? onConnectionReadyAgain,
        INntpClient? owner,
        Action? onCallCompleted,
        Action? onPermitRelease = null)
    {
        OnConnectionReadyAgain = onConnectionReadyAgain;
        Owner = owner;
        OnCallCompleted = onCallCompleted;
        OnPermitRelease = onPermitRelease;
    }

    public Action<ArticleBodyResult>? OnConnectionReadyAgain { get; }
    internal INntpClient? Owner { get; }
    internal Action? OnCallCompleted { get; }
    internal Action? OnPermitRelease { get; }
}
