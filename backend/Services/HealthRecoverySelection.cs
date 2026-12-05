using System.Text.Json;
using NzbWebDAV.Clients.RadarrSonarr;
using static NzbWebDAV.Clients.RadarrSonarr.HealthRecoveryArrClient;

namespace NzbWebDAV.Services;

internal static class HealthRecoverySelection
{
    public static string NormalizeTitle(string? title)
    {
        title ??= "";
        title = NzbWebDAV.Utils.FilenameUtil.GetJobName(
            title.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase) ? title : title + ".nzb");
        return new string(title.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    // These are the disk-upgrade decisions from Arr's UpgradeDiskSpecification.
    // The retained file is broken, so only these existing-file comparisons may be
    // bypassed. Unknown/new messages, blocklists, profile/CF minimums, language,
    // size, delay rules and all other rejections fail closed.
    internal static bool IsExistingFileRejection(string message) =>
        new[]
        {
            "Existing file meets cutoff: ",
            "Existing file on disk is of equal or higher preference: ",
            "Existing file on disk is of equal or higher revision: ",
            "Existing file on disk meets quality cutoff: ",
            "Existing file on disk meets Custom Format cutoff: ",
            "Existing file on disk has a equal or higher Custom Format score: ",
            "Existing file on disk has Custom Format score within Custom Format score increment: ",
        }.Any(prefix => message.StartsWith(prefix, StringComparison.Ordinal))
        || message == "Existing file and the Quality profile does not allow upgrades"
        || (message.StartsWith("Existing file on disk and Quality Profile '", StringComparison.Ordinal)
            && message.EndsWith("' does not allow upgrades", StringComparison.Ordinal));

    public static JsonElement? Select(IEnumerable<JsonElement> releases, string kind, Target target,
        IEnumerable<string> excludedTitles)
    {
        var excluded = excludedTitles.Select(NormalizeTitle).Where(x => x.Length > 0).ToHashSet(StringComparer.Ordinal);
        // GET /release is already prioritized by Arr, including profile order,
        // custom formats and tie breakers. Do not sort by numeric quality IDs.
        foreach (var release in releases)
        {
            if (Text(release, "protocol") != "usenet" || !Flag(release, "downloadAllowed")
                || string.IsNullOrWhiteSpace(Text(release, "guid")) || Number(release, "indexerId") <= 0
                || string.IsNullOrWhiteSpace(Text(release, "title"))
                || excluded.Contains(NormalizeTitle(Text(release, "title")))) continue;
            if (kind == "Radarr")
            {
                if (Number(release, "mappedMovieId") != target.MediaId || !Flag(release, "movieRequested")) continue;
            }
            else
            {
                var mapped = Array(release, "mappedEpisodeInfo").Select(e => Number(e, "id")).ToHashSet();
                var episodesMatch = target.SeasonPack
                    ? target.EpisodeIds.Length > 0 && target.EpisodeIds.All(mapped.Contains)
                    : mapped.SetEquals(target.EpisodeIds);
                if (Number(release, "mappedSeriesId") != target.MediaId || !Flag(release, "episodeRequested")
                    || !episodesMatch || Flag(release, "fullSeason") != target.SeasonPack) continue;
                if (target.SeasonPack && Number(release, "mappedSeasonNumber") != target.SeasonNumber) continue;
            }
            if (target.DeleteBeforeSearch
                ? !MeetsProfileRequirements(release, target.Profile)
                : (target.ComparisonFiles ?? [target.File]).Any(file => !CanImportWithoutDowngrade(release, file, target.Profile))) continue;
            var rejections = Object(release, "rejections");
            if (rejections.ValueKind != JsonValueKind.Array || Flag(release, "temporarilyRejected")) continue;
            var messages = rejections.EnumerateArray().ToArray();
            if (messages.Any(m => m.ValueKind != JsonValueKind.String || !IsExistingFileRejection(m.GetString()!))) continue;
            if (messages.Length == 0 && (!Flag(release, "approved") || Flag(release, "rejected"))) continue;
            return release;
        }
        return null;
    }

    internal static bool MeetsProfileRequirements(JsonElement release, JsonElement profile)
    {
        var qualityId = Number(Object(Object(release, "quality"), "quality"), "id");
        if (qualityId <= 0 || Object(release, "customFormatScore").ValueKind != JsonValueKind.Number
            || Number(release, "customFormatScore") < Number(profile, "minFormatScore")) return false;
        return Array(profile, "items").Any(group => Flag(group, "allowed")
            && (Array(group, "items") is { Length: > 0 } children ? children : [group])
                .Any(item => Flag(item, "allowed") && Number(Object(item, "quality"), "id") == qualityId));
    }

    internal static bool CanImportWithoutDowngrade(JsonElement release, JsonElement file, JsonElement profile)
    {
        var candidateQuality = Object(release, "quality");
        var oldQuality = Object(file, "quality");
        var candidateId = Number(Object(candidateQuality, "quality"), "id");
        var oldId = Number(Object(oldQuality, "quality"), "id");
        var candidateRank = -1;
        var oldRank = -1;
        var allowed = false;
        var items = Array(profile, "items");
        for (var rank = 0; rank < items.Length; rank++)
        {
            var children = Array(items[rank], "items");
            foreach (var item in children.Length == 0 ? [items[rank]] : children)
            {
                var id = Number(Object(item, "quality"), "id");
                if (id == oldId && id > 0) oldRank = rank;
                if (id == candidateId && id > 0)
                {
                    candidateRank = rank;
                    allowed = Flag(items[rank], "allowed") && Flag(item, "allowed");
                }
            }
        }
        if (!allowed || oldRank < 0 || candidateRank < oldRank
            || Object(release, "customFormatScore").ValueKind != JsonValueKind.Number
            || Number(release, "customFormatScore") < Number(profile, "minFormatScore")) return false;
        if (candidateRank > oldRank) return true;
        // Conservative even when 'prefer propers' is disabled: never pick a
        // revision or CF downgrade that Arr might reject during automatic import.
        var revision = Object(candidateQuality, "revision");
        var previous = Object(oldQuality, "revision");
        return Object(file, "customFormatScore").ValueKind == JsonValueKind.Number
            && Number(release, "customFormatScore") >= Number(file, "customFormatScore")
            && Number(revision, "version") >= Number(previous, "version")
            && Number(revision, "real") >= Number(previous, "real")
            && (!Flag(previous, "isRepack") || Flag(revision, "isRepack"));
    }

    internal static void ValidateDownloadSettings(JsonElement settings)
    {
        if (!Flag(settings, "enableCompletedDownloadHandling"))
            throw new InvalidOperationException("Enable Completed Download Handling in Arr before requesting recovery.");
        if (!Flag(settings, "autoRedownloadFailed")
            || !Flag(settings, "autoRedownloadFailedFromInteractiveSearch"))
            throw new InvalidOperationException("Enable Redownload Failed and Redownload Failed from Interactive Search in Arr so failed replacements can be retried automatically. No settings were changed or download sent.");
    }

    public static async Task<int> SelectDownloadClientAsync(IEnumerable<JsonElement> clients,
        Func<JsonElement, CancellationToken, Task<bool>> isTarget, CancellationToken ct)
    {
        // Arr may mask secret field values; an API-key string comparison cannot
        // identify the configured downloader. Prove destination identity instead.
        var candidates = clients.Where(c => Flag(c, "enable") && Text(c, "implementation") == "Sabnzbd"
            && Number(c, "id") > 0).ToArray();
        if (candidates.Length == 0)
            throw new InvalidOperationException("Arr has no enabled SABnzbd download client. Enable its nzbdavex client; no download was sent.");
        var matches = new List<int>();
        foreach (var candidate in candidates)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                if (await isTarget(candidate, timeout.Token)) matches.Add(Number(candidate, "id"));
            }
            catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                throw new InvalidOperationException("An enabled SABnzbd client's destination could not be checked. Check its host, port and URL base, or disable unused entries. No download was sent.");
            }
        }
        if (matches.Count == 0)
            throw new InvalidOperationException("None of Arr's enabled SABnzbd clients reaches this nzbdavex recovery instance. Check the nzbdavex client's host, port and URL base. No download was sent.");
        if (matches.Count > 1)
            throw new InvalidOperationException("Multiple enabled SABnzbd entries point to this nzbdavex instance. Leave one enabled for recovery. No download was sent.");
        return matches[0];
    }
}
