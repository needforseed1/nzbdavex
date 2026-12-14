using System.Net;
using System.Text.Json;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Clients.RadarrSonarr;

/// <summary>Scoped Arr recovery, with persisted file snapshots before deletion and interactive search.</summary>
public sealed class HealthRecoveryArrClient(string host, string apiKey, string kind, HttpClient? transport = null)
    : ArrClient(host, apiKey, transport)
{
    public string Kind { get; } = kind;
    public sealed record Target(int MediaId, int FileId, string LinkPath, string? SceneName,
        int[] EpisodeIds, int[] EpisodeNumbers, int SeasonNumber, JsonElement File, JsonElement Profile,
        bool SeasonPack = false, Target[]? SourceFiles = null, JsonElement[]? ComparisonFiles = null,
        bool DeleteBeforeSearch = false, Guid[]? SourceItemIds = null, Target[]? DeletionFiles = null);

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

    public async Task<Target> ScopeTargetAsync(string originalNzbName, IReadOnlyList<Target> files, CancellationToken ct, bool episodeOnly = false)
    {
        if (files.Count == 0 || files.Any(f => f.MediaId <= 0 || f.FileId <= 0)
            || files.Select(f => f.MediaId).Distinct().Count() != 1)
            throw new InvalidOperationException("The original NZB maps to multiple or unknown Arr titles. No download was sent.");
        var first = files[0];
        if (Kind == "Radarr")
        {
            if (files.Count != 1) throw new InvalidOperationException("The movie NZB has ambiguous library coverage. No download was sent.");
            return first with { SourceFiles = files.ToArray(), DeletionFiles = files.ToArray() };
        }
        if (episodeOnly)
        {
            if (files.Count != 1 || first.EpisodeIds.Length == 0 || first.EpisodeIds.Any(id => id <= 0))
                throw new InvalidOperationException("Episode recovery requires exactly one imported file with known episode coverage.");
            var actual = (await Get<JsonElement[]>($"/episode?seriesId={first.MediaId}", ct))
                .Where(e => Number(e, "episodeFileId") == first.FileId).ToArray();
            if (!actual.Select(e => Number(e, "id")).ToHashSet().SetEquals(first.EpisodeIds)
                || actual.Any(e => Number(e, "seasonNumber") != first.SeasonNumber))
                throw new InvalidOperationException("Sonarr's episode file changed while resolving recovery. Search again.");
            return first with { SeasonPack = false, SourceFiles = files.ToArray(),
                ComparisonFiles = [first.File], DeletionFiles = files.ToArray() };
        }
        var tag = FilenameMatcher.ParseEpisode(originalNzbName)
            ?? throw new InvalidOperationException("Cannot determine whether the original NZB is a season pack or episode. Recovery will not guess.");
        if (files.Any(f => f.SeasonNumber != tag.Season))
            throw new InvalidOperationException("The original NZB's season does not match all of its library files. No download was sent.");
        var seasonEpisodes = (await Get<JsonElement[]>($"/episode?seriesId={first.MediaId}", ct))
            .Where(e => Number(e, "seasonNumber") == tag.Season).ToArray();
        if (tag.Episode is null)
        {
            var now = DateTimeOffset.UtcNow;
            if (seasonEpisodes.Any(e => Number(e, "episodeFileId") == 0 && !IsExplicitlyUnmonitored(e) && IsUnaired(e, now)))
                throw new InvalidOperationException("The season still has unaired episodes, so full-season replacement cannot safely replace it. No files were deleted.");
            seasonEpisodes = seasonEpisodes
                .Where(e => Number(e, "episodeFileId") > 0 || (!IsExplicitlyUnmonitored(e) && !IsUnaired(e, now)))
                .ToArray();
        }
        var episodes = seasonEpisodes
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
        var deletionFiles = comparisonFiles.Select(file =>
        {
            var id = Number(file, "id");
            var covered = episodes.Where(e => Number(e, "episodeFileId") == id).ToArray();
            var path = Text(file, "path");
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidOperationException("Sonarr returned a season file without a path. Recovery cannot safely delete it.");
            return new Target(first.MediaId, id, path, Text(file, "sceneName"),
                covered.Select(e => Number(e, "id")).ToArray(), covered.Select(e => Number(e, "episodeNumber")).ToArray(),
                first.SeasonNumber, file, first.Profile);
        }).ToArray();
        return first with
        {
            EpisodeIds = ids.Order().ToArray(), EpisodeNumbers = episodes.Select(e => Number(e, "episodeNumber")).Order().ToArray(),
            SeasonPack = tag.Episode is null, SourceFiles = files.ToArray(), ComparisonFiles = comparisonFiles,
            DeletionFiles = deletionFiles,
        };
    }

    // Re-read the selected scope before each deletion. IDs are saved before any mutation,
    // so retrying after a timeout never deletes a newly imported replacement.
    public async Task DeleteFilesAsync(Target target, CancellationToken ct)
    {
        var snapshots = target.DeletionFiles
            ?? throw new InvalidOperationException("Recovery has no saved deletion scope. No files were deleted.");
        if (snapshots.Length == 0 || snapshots.Any(f => f.MediaId != target.MediaId || f.FileId <= 0
                || string.IsNullOrWhiteSpace(f.LinkPath)) || snapshots.Select(f => f.FileId).Distinct().Count() != snapshots.Length)
            throw new InvalidOperationException("Recovery's saved deletion scope is invalid. No files were deleted.");
        foreach (var snapshot in snapshots)
        {
            var current = await CurrentScopeFilesAsync(target, ct);
            if (current.Any(file => !snapshots.Any(saved => saved.FileId == Number(file, "id")
                    && saved.LinkPath == Text(file, "path"))))
                throw new InvalidOperationException("Arr has a new or changed file in the recovery scope. It was not deleted; review the replacement before retrying.");
            if (!current.Any(file => Number(file, "id") == snapshot.FileId)) continue;
            var status = await Delete($"/{(Kind == "Radarr" ? "moviefile" : "episodefile")}/{snapshot.FileId}", ct: ct);
            if (status != HttpStatusCode.NotFound && ((int)status < 200 || (int)status >= 300))
                throw new HttpRequestException("Arr could not delete the original library file.", null, status);
        }
        if (!await IsMissingAsync(target, ct))
            throw new InvalidOperationException("Arr still has an imported file in the recovery scope. No replacement search was started.");
    }

    public async Task<bool> IsMissingAsync(Target target, CancellationToken ct) =>
        (await CurrentScopeFilesAsync(target, ct)).Length == 0;

    public async Task<bool> IsQueueClearAsync(Target target, CancellationToken ct)
    {
        // Include every protocol. An incomplete queue cannot rule out a pending replacement.
        var queue = await Get<JsonElement>("/queue?pageSize=5000", ct);
        var records = Array(queue, "records");
        if (Object(queue, "records").ValueKind != JsonValueKind.Array
            || Object(queue, "totalRecords").ValueKind != JsonValueKind.Number
            || Number(queue, "totalRecords") != records.Length) return false;
        return records.All(record =>
        {
            var mediaId = Number(record, Kind == "Radarr" ? "movieId" : "seriesId");
            if (mediaId <= 0) return false;
            if (mediaId != target.MediaId) return true;
            var episodeId = Number(record, "episodeId");
            return Kind == "Sonarr" && episodeId > 0 && !target.EpisodeIds.Contains(episodeId);
        });
    }

    public async Task<bool> HasReplacementFilesAsync(Target target, CancellationToken ct)
    {
        var originals = target.DeletionFiles
            ?? throw new InvalidOperationException("Recovery has no saved original file scope.");
        var files = await CurrentScopeFilesAsync(target, ct, requireComplete: true);
        return files.Length > 0 && files.All(file => originals.All(original => original.FileId != Number(file, "id")));
    }

    private async Task<JsonElement[]> CurrentScopeFilesAsync(Target target, CancellationToken ct, bool requireComplete = false)
    {
        if (target.MediaId <= 0) throw new InvalidOperationException("Recovery has no valid Arr title.");
        if (Kind == "Radarr")
        {
            var movie = await Get<JsonElement>($"/movie/{target.MediaId}", ct);
            if (Number(movie, "id") != target.MediaId)
                throw new InvalidOperationException("The recovery movie no longer exists in Radarr.");
            var file = Object(movie, "movieFile");
            if (Number(file, "id") <= 0)
            {
                if (Flag(movie, "hasFile") || Number(movie, "movieFileId") > 0)
                    throw new InvalidOperationException("Radarr returned incomplete movie file information.");
                return [];
            }
            return [file];
        }
        var series = await Get<JsonElement>($"/series/{target.MediaId}", ct);
        if (Number(series, "id") != target.MediaId)
            throw new InvalidOperationException("The recovery series no longer exists in Sonarr.");
        var allEpisodes = await Get<JsonElement[]>($"/episode?seriesId={target.MediaId}", ct);
        var requested = target.EpisodeIds.ToHashSet();
        var episodes = allEpisodes.Where(e => requested.Contains(Number(e, "id"))).ToArray();
        var now = DateTimeOffset.UtcNow;
        var expectedSeasonIds = allEpisodes
            .Where(e => Number(e, "seasonNumber") == target.SeasonNumber
                && (requested.Contains(Number(e, "id")) || Number(e, "episodeFileId") > 0
                    || (!IsExplicitlyUnmonitored(e) && !IsUnaired(e, now))))
            .Select(e => Number(e, "id")).ToHashSet();
        if (requested.Count == 0 || requested.Any(id => id <= 0) || episodes.Length != requested.Count
            || episodes.Any(e => Number(e, "seasonNumber") != target.SeasonNumber)
            || (target.SeasonPack && !expectedSeasonIds.SetEquals(requested)))
            throw new InvalidOperationException("Sonarr's episode coverage changed. Recovery cannot safely continue.");
        if (episodes.Any(e => Object(e, "episodeFileId").ValueKind != JsonValueKind.Number
                || Number(e, "episodeFileId") < 0 || (Flag(e, "hasFile") && Number(e, "episodeFileId") == 0)))
            throw new InvalidOperationException("Sonarr returned incomplete episode file information.");
        if (requireComplete && episodes.Any(e => Number(e, "episodeFileId") == 0)) return [];
        var ids = episodes.Select(e => Number(e, "episodeFileId")).Where(id => id > 0).ToHashSet();
        if (ids.Count == 0) return [];
        // A multi-episode file must not be deleted if it also covers an episode outside the saved scope.
        if (allEpisodes.Any(e => ids.Contains(Number(e, "episodeFileId")) && !requested.Contains(Number(e, "id"))))
            throw new InvalidOperationException("A current episode file also covers episodes outside the recovery scope.");
        var files = (await Get<JsonElement[]>($"/episodefile?seriesId={target.MediaId}", ct))
            .Where(f => ids.Contains(Number(f, "id"))).ToArray();
        if (files.Length != ids.Count || files.Any(f => string.IsNullOrWhiteSpace(Text(f, "path"))))
            throw new InvalidOperationException("Sonarr's current episode files changed while checking recovery.");
        return files;
    }

    public async Task<Target> RefreshProfileAsync(Target target, CancellationToken ct)
    {
        var title = await Get<JsonElement>($"/{(Kind == "Radarr" ? "movie" : "series")}/{target.MediaId}", ct);
        var profileId = Number(title, "qualityProfileId");
        if (target.MediaId <= 0 || Number(title, "id") != target.MediaId || profileId <= 0)
            throw new InvalidOperationException("Arr cannot establish the recovery title's current quality profile.");
        var profile = await Get<JsonElement>($"/qualityprofile/{profileId}", ct);
        if (Number(profile, "id") != profileId || Object(profile, "items").ValueKind != JsonValueKind.Array
            || Object(profile, "minFormatScore").ValueKind != JsonValueKind.Number)
            throw new InvalidOperationException("Arr returned an incomplete recovery quality profile.");
        return target with { Profile = profile };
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
        var challenge = HealthRecoveryTargetProof.NewChallenge();
        var uri = new UriBuilder(Flag(Field("useSsl"), "value") ? "https" : "http", host, port,
            (urlBase.Length == 0 ? "" : "/" + urlBase) + "/api")
        { Query = $"mode=health_recovery_target&runId={runId}&challenge={challenge}" };
        using var request = new HttpRequestMessage(HttpMethod.Get, uri.Uri);
        request.Headers.Add(HealthRecoveryTargetProof.RequestHeader,
            HealthRecoveryTargetProof.Request(apiKey, runId, challenge));
        using var response = await TransportClient.SendAsync(request, ct);
        if ((int)response.StatusCode >= 500) response.EnsureSuccessStatusCode();
        if (!response.IsSuccessStatusCode) return false;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        try
        {
            var result = await JsonSerializer.DeserializeAsync<JsonElement>(stream, cancellationToken: ct);
            return Flag(result, "status") && Text(result, "runId") == runId.ToString()
                && HealthRecoveryTargetProof.Matches(HealthRecoveryTargetProof.Response(apiKey, runId, challenge),
                    Text(result, "proof"));
        }
        catch (JsonException) { return false; }
    }

    public async Task<JsonElement[]> HistoryAsync(Target target, string? downloadId, CancellationToken ct,
        int afterId = 0)
    {
        var query = downloadId is not null ? "downloadId=" + Uri.EscapeDataString(downloadId)
            : Kind == "Radarr" ? $"movieIds={target.MediaId}" : $"seriesIds={target.MediaId}";
        var records = new Dictionary<int, JsonElement>();
        for (var page = 1; ; page++)
        {
            var history = await Get<JsonElement>($"/history?{query}&page={page}&pageSize=1000&sortKey=id&sortDirection=descending", ct);
            var batch = Array(history, "records");
            var added = 0;
            foreach (var record in batch)
                if (records.TryAdd(Number(record, "id"), record)) added++;
            if (batch.Length > 0 && added == 0)
                throw new InvalidOperationException("Arr history could not be read completely. Recovery will retry monitoring.");
            // Monitoring only uses events newer than its durable submission
            // baseline. Descending IDs let us stop before paging through the
            // entire lifetime of a movie or series on every poll.
            if (afterId > 0 && batch.Any(record => Number(record, "id") is var id && id > 0 && id <= afterId)) break;
            if (batch.Length == 0 || page * 1000 >= Number(history, "totalRecords")) break;
            if (page >= 100)
                throw new InvalidOperationException("Arr history could not be read completely. Recovery will retry monitoring.");
        }
        return afterId > 0
            ? records.Values.Where(record => Number(record, "id") > afterId).ToArray()
            : records.Values.ToArray();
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

    internal static bool IsExplicitlyUnmonitored(JsonElement episode) =>
        Object(episode, "monitored").ValueKind == JsonValueKind.False;

    internal static bool IsUnaired(JsonElement episode, DateTimeOffset now)
    {
        var airDate = Object(episode, "airDateUtc");
        if (airDate.ValueKind == JsonValueKind.Null) return true;
        return airDate.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(airDate.GetString(), out var parsed)
            && parsed > now;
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
