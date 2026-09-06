using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Api.SabControllers.GetHistory;

/// <summary>
/// Opt-in, metadata-only handoff for a single completed import. No article reads or
/// stream opens belong here: completion (including import health checks) is the gate.
/// </summary>
public sealed class CompletedFileManifest
{
    public const int MaximumFiles = 1024;

    [JsonPropertyName("version")] public int Version => 1;
    [JsonPropertyName("complete")] public bool Complete => true;
    [JsonPropertyName("files")] public required List<FileEntry> Files { get; init; }

    public sealed record FileEntry(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("webdav_path")] string WebdavPath);

    internal static async Task<CompletedFileManifest?> BuildAsync(
        HistoryItem history, DavItem? folder, IQueryable<DavItem> items,
        CancellationToken cancellationToken)
    {
        if (history.DownloadStatus != HistoryItem.DownloadStatusOption.Completed ||
            folder is null || folder.Type != DavItem.ItemType.Directory ||
            folder.Id != history.DownloadDirId ||
            !folder.Path.StartsWith("/content/", StringComparison.Ordinal)) return null;

        var prefix = folder.Path.TrimEnd('/') + "/";
        var files = await items.AsNoTracking()
            .Where(x => x.Type == DavItem.ItemType.UsenetFile && x.Path.StartsWith(prefix))
            .OrderBy(x => x.Path).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.Path, x.FileSize })
            .Take(MaximumFiles + 1)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // Never publish a partial season pack or invent sizes. Absence means the
        // caller must use ordinary WebDAV discovery, including for empty mounts.
        if (files.Count is 0 or > MaximumFiles || files.Any(x => x.FileSize is null or < 0))
            return null;

        var entries = new List<FileEntry>(files.Count);
        foreach (var file in files)
        {
            if (!file.Path.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var name = file.Path[prefix.Length..];
            if (name.Split('/').Any(x => x is "" or "." or "..") || name.Contains('\\')) return null;
            var id = file.Id.ToString();
            var idPath = "/.ids/" + string.Join("/", id.Take(DavItem.IdPrefixLength)) + "/" + id;
            entries.Add(new FileEntry(id, name, file.FileSize!.Value, idPath));
        }
        return new CompletedFileManifest { Files = entries };
    }
}
