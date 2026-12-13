using System.Runtime.CompilerServices;
using Microsoft.Extensions.Caching.Memory;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Streams;
using UsenetSharp.Exceptions;
using UsenetSharp.Streams;

namespace NzbWebDAV.Clients.Usenet;

/// <summary>
/// A message ID can identify different valid bodies across providers. Only retry
/// after a contradiction. Never use an ID-only cache to resolve a collision.
/// </summary>
internal static class ArticleContentRecovery
{
    private readonly record struct Key(string Id, long Size, int Count);
    private static readonly ConditionalWeakTable<INntpClient, MemoryCache> Rejections = new();

    internal static bool HasConflict(INntpClient client, string id, long size, int count) =>
        Rejections.TryGetValue(client, out var cache) && cache.TryGetValue(new Key(id, size, count), out _);

    internal static async Task VerifyAsync(INntpClient client, string segmentId, long volumeSize,
        int segmentCount, CancellationToken ct)
    {
        await using var body = await RecoverAsync(client, segmentId, volumeSize, segmentCount, ct, recheck: true);
    }

    internal static async Task<CachedYencStream> RecoverAsync(INntpClient client, string segmentId,
        long volumeSize, int segmentCount, CancellationToken ct, bool recheck = false)
    {
        var key = new Key(segmentId, volumeSize, segmentCount);
        var cache = Rejections.GetValue(client, _ => new MemoryCache(new MemoryCacheOptions { SizeLimit = 1024 }));
        var excluded = !recheck && cache.TryGetValue(key, out string[]? known) && known != null
            ? new HashSet<string>(known) : [];
        var previous = MultiProviderNntpClient.AttributionContext.Value;
        var attribution = new MultiProviderNntpClient.ResponderAttribution { ExcludedProviderIds = excluded };
        MultiProviderNntpClient.AttributionContext.Value = attribution;
        try
        {
            using var budget = ContextualCancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(30));
            while (true)
            {
                budget.Token.ThrowIfCancellationRequested();
                var response = await client.DecodedBodyAsync(segmentId, budget.Token).ConfigureAwait(false);
                await using var body = response.Stream;
                if (body is null) break;
                var match = await TryReadFirstPartAsync(body, key, budget.Token).ConfigureAwait(false);
                if (match != null)
                {
                    if (excluded.Count == 0) cache.Remove(key);
                    return match;
                }
                if (attribution.ProviderId is not { } provider || !excluded.Add(provider)) break;
                cache.Set(key, excluded.ToArray(), new MemoryCacheEntryOptions()
                    .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(15)));
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is
            UsenetArticleNotFoundException or UsenetArticleUnverifiableException or RetryableDownloadException
            or IOException or TimeoutException or OperationCanceledException or UsenetException)
        {
            // A missing or unreachable alternative cannot turn contradictory
            // content into proof that the article is missing on every provider.
        }
        finally { MultiProviderNntpClient.AttributionContext.Value = previous; }
        ct.ThrowIfCancellationRequested();
        throw new ArticleContentMismatchException(segmentId, volumeSize, segmentCount);
    }

    private static async Task<CachedYencStream?> TryReadFirstPartAsync(YencStream body, Key key, CancellationToken ct)
    {
        try
        {
            var header = await body.GetYencHeadersAsync(ct).ConfigureAwait(false);
            if (header is not { PartNumber: 1, PartOffset: 0, PartSize: > 0 and <= 16 * 1024 * 1024 }
                || header.PartSize >= key.Size || header.FileSize != key.Size || header.TotalParts != key.Count)
                return null;

            // Validate the entire part before exposing bytes or resuming read-ahead.
            var bytes = new byte[header.PartSize];
            await body.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            if (await body.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0) return null;
            return new CachedYencStream(header, new MemoryStream(bytes, writable: false));
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or YencPartTooShortException)
        {
            return null;
        }
    }
}
