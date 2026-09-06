using System.Text.Json;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Clients.RadarrSonarr;

/// <summary>Non-destructive, interactive Arr search/grab. Never calls RemoveAndSearch.</summary>
public sealed class HealthRecoveryArrClient(string host, string apiKey, string kind, HttpClient? transport = null)
    : ArrClient(host, apiKey, transport)
{
    public string Kind { get; } = kind;
    public sealed record Target(int MediaId, int FileId, string LinkPath, string? SceneName,
        int[] EpisodeIds, int[] EpisodeNumbers, int SeasonNumber, JsonElement File, JsonElement Profile,
        bool SeasonPack = false, Target[]? SourceFiles = null, JsonElement[]? ComparisonFiles = null);

    public async Task<List<Target>> ResolveAsync(IReadOnlySet<string> paths, CancellationToken ct)
    {
        var matches = new List<Target>();
        if (Kind == "Radarr")
        {
            foreach (var movie in await Get<JsonElement[]>("/movie", ct))
            {
                var file = Object(movie, "movieFile");
                var path = Text(file, "path");
                if (path is not null && paths.Contains(path) && Number(file, "id") > 0)
                    matches.Add(new(Number(movie, "id"), Number(file, "id"), path,
                        Text(file, "sceneName"), [], [], 0,
                        await Get<JsonElement>($"/moviefile/{Number(file, "id")}", ct),
                        await Get<JsonElement>($"/qualityprofile/{Number(movie, "qualityProfileId")}", ct)));
            }
        }
        else
        {
            foreach (var series in await Get<JsonElement[]>("/series", ct))
            {
                var root = Text(series, "path");
                if (root is null || !paths.Any(p => p.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal))) continue;
                var seriesId = Number(series, "id");
                foreach (var file in await Get<JsonElement[]>($"/episodefile?seriesId={seriesId}", ct))
                {
                    var path = Text(file, "path");
                    if (path is null || !paths.Contains(path)) continue;
                    var fileId = Number(file, "id");
                    var episodes = await Get<JsonElement[]>($"/episode?episodeFileId={fileId}", ct);
                    if (episodes.Length == 0 || episodes.Select(e => Number(e, "seasonNumber")).Distinct().Count() != 1) continue;
                    matches.Add(new(seriesId, fileId, path, Text(file, "sceneName"),
                        episodes.Select(e => Number(e, "id")).ToArray(),
                        episodes.Select(e => Number(e, "episodeNumber")).ToArray(), Number(episodes[0], "seasonNumber"), file,
                        await Get<JsonElement>($"/qualityprofile/{Number(series, "qualityProfileId")}", ct)));
                }
            }
        }
        return matches;
    }

    public async Task<Target> ScopeTargetAsync(string originalNzbName, IReadOnlyList<Target> files, CancellationToken ct)
    {
        if (files.Count == 0 || files.Any(f => f.MediaId <= 0 || f.FileId <= 0)
            || files.Select(f => f.MediaId).Distinct().Count() != 1)
            throw new InvalidOperationException("The original NZB maps to multiple or unknown Arr titles. No download was sent.");
        var first = files[0];
        if (Kind == "Radarr")
        {
            if (files.Count != 1) throw new InvalidOperationException("The movie NZB has ambiguous library coverage. No download was sent.");
            return first with { SourceFiles = files.ToArray() };
        }
        var tag = FilenameMatcher.ParseEpisode(originalNzbName)
            ?? throw new InvalidOperationException("Cannot determine whether the original NZB is a season pack or episode. Recovery will not guess.");
        if (files.Any(f => f.SeasonNumber != tag.Season))
            throw new InvalidOperationException("The original NZB's season does not match all of its library files. No download was sent.");
        var episodes = (await Get<JsonElement[]>($"/episode?seriesId={first.MediaId}", ct))
            .Where(e => Number(e, "seasonNumber") == tag.Season)
            .Where(e => tag.Episode is null || (Number(e, "episodeNumber") >= tag.Episode
                && Number(e, "episodeNumber") <= (tag.EpisodeEnd ?? tag.Episode))).ToArray();
        var ids = episodes.Select(e => Number(e, "id")).ToHashSet();
        if (ids.Count == 0 || ids.Any(id => id <= 0) || files.Any(f => f.EpisodeIds.Any(id => !ids.Contains(id)))
            || files.Any(f => episodes.Any(e => f.EpisodeIds.Contains(Number(e, "id")) && Number(e, "episodeFileId") != f.FileId))
            || (tag.Episode is { } start && episodes.Length != (tag.EpisodeEnd ?? start) - start + 1))
            throw new InvalidOperationException("Sonarr cannot establish the original NZB's episode coverage. No download was sent.");
        var currentFileIds = episodes.Select(e => Number(e, "episodeFileId")).Where(id => id > 0).ToHashSet();
        var comparisonFiles = (await Get<JsonElement[]>($"/episodefile?seriesId={first.MediaId}", ct))
            .Where(f => currentFileIds.Contains(Number(f, "id"))).ToArray();
        if (comparisonFiles.Length != currentFileIds.Count)
            throw new InvalidOperationException("Sonarr's current season files changed while resolving recovery. Search again.");
        return first with
        {
            EpisodeIds = ids.Order().ToArray(), EpisodeNumbers = episodes.Select(e => Number(e, "episodeNumber")).Order().ToArray(),
            SeasonPack = tag.Episode is null, SourceFiles = files.ToArray(), ComparisonFiles = comparisonFiles,
        };
    }

    public Task<JsonElement[]> SearchAsync(Target target, CancellationToken ct) => Get<JsonElement[]>(
        Kind == "Radarr" ? $"/release?movieId={target.MediaId}" : target.SeasonPack
            ? $"/release?seriesId={target.MediaId}&seasonNumber={target.SeasonNumber}"
            : $"/release?episodeId={target.EpisodeIds[0]}", ct);

    public Task<JsonElement> GrabAsync(JsonElement release, Target target, int downloadClientId, CancellationToken ct) =>
        Post<JsonElement>("/release", new
        {
            guid = Text(release, "guid"), indexerId = Number(release, "indexerId"), downloadClientId,
        }, ct);

    public Task<JsonElement> DownloadSettingsAsync(CancellationToken ct) => Get<JsonElement>("/config/downloadclient", ct);

    public Task<JsonElement[]> DownloadClientsAsync(CancellationToken ct) => Get<JsonElement[]>("/downloadclient", ct);

    public async Task<bool> IsDownloadTargetAsync(JsonElement client, string apiKey, Guid runId, CancellationToken ct)
    {
        var fields = Array(client, "fields");
        JsonElement Field(string name) => fields.FirstOrDefault(f => Text(f, "name") == name);
        var host = Text(Field("host"), "value");
        var port = Number(Field("port"), "value");
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
            return false;
        var urlBase = Text(Field("urlBase"), "value")?.Trim('/') ?? "";
        var uri = new UriBuilder(Flag(Field("useSsl"), "value") ? "https" : "http", host, port,
            (urlBase.Length == 0 ? "" : "/" + urlBase) + "/api")
        { Query = "mode=health_recovery_target&runId=" + runId };
        using var request = new HttpRequestMessage(HttpMethod.Get, uri.Uri);
        request.Headers.Add("X-Api-Key", apiKey);
        using var response = await TransportClient.SendAsync(request, ct);
        if ((int)response.StatusCode >= 500) response.EnsureSuccessStatusCode();
        if (!response.IsSuccessStatusCode) return false;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        try
        {
            var result = await JsonSerializer.DeserializeAsync<JsonElement>(stream, cancellationToken: ct);
            return Flag(result, "status") && Text(result, "runId") == runId.ToString();
        }
        catch (JsonException) { return false; }
    }

    public async Task<JsonElement[]> HistoryAsync(Target target, string? downloadId, CancellationToken ct)
    {
        var query = downloadId is not null ? "downloadId=" + Uri.EscapeDataString(downloadId)
            : Kind == "Radarr" ? $"movieIds={target.MediaId}" : target.SeasonPack
                ? $"seriesIds={target.MediaId}" : $"episodeId={target.EpisodeIds[0]}";
        var history = await Get<JsonElement>($"/history?{query}&pageSize=1000&sortKey=date&sortDirection=descending", ct);
        return Array(history, "records");
    }

    public async Task<bool> StillOwnsFileAsync(Target target, CancellationToken ct, bool requireAll = false)
    {
        if (Kind == "Radarr")
        {
            var movie = await Get<JsonElement>($"/movie/{target.MediaId}", ct);
            var file = Object(movie, "movieFile");
            return Number(file, "id") == target.FileId && Text(file, "path") == target.LinkPath;
        }
        var files = await Get<JsonElement[]>($"/episodefile?seriesId={target.MediaId}", ct);
        var originals = target.SourceFiles ?? [target];
        bool Exists(Target original) => files.Any(f => Number(f, "id") == original.FileId && Text(f, "path") == original.LinkPath);
        return requireAll ? originals.All(Exists) : originals.Any(Exists);
    }

    internal static JsonElement Object(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    internal static string? Text(JsonElement value, string name) =>
        Object(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;
    internal static int Number(JsonElement value, string name) =>
        Object(value, name) is { ValueKind: JsonValueKind.Number } property && property.TryGetInt32(out var number) ? number : 0;
    internal static bool Flag(JsonElement value, string name) => Object(value, name).ValueKind == JsonValueKind.True;
    internal static JsonElement[] Array(JsonElement value, string name) =>
        Object(value, name) is { ValueKind: JsonValueKind.Array } property ? property.EnumerateArray().ToArray() : [];
}
