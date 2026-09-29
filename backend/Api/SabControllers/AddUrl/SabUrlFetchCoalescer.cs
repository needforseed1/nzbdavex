using NzbWebDAV.Config;
using NzbWebDAV.Services;

namespace NzbWebDAV.Api.SabControllers.AddUrl;

/// <summary>
/// Shares SABnzbd <c>addurl</c> downloads by URL. Clients retry an add when a
/// cold indexer is slow, and a retry should join the running download instead
/// of starting over and spending another indexer hit.
/// </summary>
public class SabUrlFetchCoalescer : FetchCoalescer<SabUrlFetchCoalescer.FetchedNzb>
{
    public SabUrlFetchCoalescer(ConfigManager configManager) : base(configManager) { }

    public sealed record FetchedNzb(byte[] Bytes, string? ResponseFileName, string? ContentType);
}
