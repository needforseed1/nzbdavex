using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Services;

namespace NzbWebDAV.Api.Controllers.GetHealthCheckUpcoming;

[ApiController]
[Route("api/get-health-check-upcoming")]
public class GetHealthCheckUpcomingController(
    DavDatabaseClient dbClient,
    ConfigManager config,
    HealthRecheckCoordinator coordinator,
    HealthCheckLinkFilter? linkFilter = null) : BaseApiController
{
    internal sealed record FileCandidate(
        Guid Id, Guid? NzbBlobId, string Path, long? FileSize,
        DateTimeOffset? NextHealthCheck, DateTimeOffset? ReleaseDate);

    internal sealed record PendingJob(Guid DavItemId, Guid RunId, bool Manual, long RequestedAt);

    internal static async Task<GetHealthCheckUpcomingResponse> QueryAsync(
        DavDatabaseClient dbClient,
        bool automaticEnabled,
        Guid? activeRun,
        IReadOnlySet<Guid>? skipped,
        GetHealthCheckUpcomingRequest request,
        DateTimeOffset now)
    {
        var ct = request.CancellationToken;
        var horizon = now.AddHours(24);
        var pendingQuery = dbClient.Ctx.HealthCheckJobs.AsNoTracking().Where(x => x.State == "Pending");
        if (!automaticEnabled) pendingQuery = pendingQuery.Where(x => x.Manual);
        var pendingJobs = await pendingQuery
            .Select(x => new PendingJob(x.DavItemId, x.RunId, x.Manual, x.RequestedAt))
            .ToDictionaryAsync(x => x.DavItemId, ct).ConfigureAwait(false);

        if (!automaticEnabled && pendingJobs.Count == 0)
        {
            return new GetHealthCheckUpcomingResponse
            {
                AutomaticEnabled = false,
                DueNow = new(0, 0, 0),
                Next24Hours = new(0, 0, 0),
                TotalCount = 0,
                Items = [],
            };
        }

        var checkable = HealthCheckService.GetHealthCheckQueueItemsQuery(dbClient).AsNoTracking();
        var candidates = automaticEnabled
            ? await checkable
                .Where(x => x.NextHealthCheck == null || x.NextHealthCheck <= horizon)
                .Select(x => new FileCandidate(x.Id, x.NzbBlobId, x.Path, x.FileSize, x.NextHealthCheck, x.ReleaseDate))
                .ToListAsync(ct).ConfigureAwait(false)
            : [];

        if (pendingJobs.Count > 0)
        {
            var seen = candidates.Select(x => x.Id).ToHashSet();
            var missingPendingIds = pendingJobs.Keys.Where(id => !seen.Contains(id)).ToArray();
            foreach (var chunk in missingPendingIds.Chunk(500))
            {
                var extra = await checkable
                    .Where(x => chunk.Contains(x.Id))
                    .Select(x => new FileCandidate(x.Id, x.NzbBlobId, x.Path, x.FileSize, x.NextHealthCheck, x.ReleaseDate))
                    .ToListAsync(ct).ConfigureAwait(false);
                candidates.AddRange(extra);
            }
        }

        return BuildResponse(candidates, pendingJobs, automaticEnabled, activeRun, skipped, request, now);
    }

    internal static GetHealthCheckUpcomingResponse BuildResponse(
        IEnumerable<FileCandidate> candidates,
        IReadOnlyDictionary<Guid, PendingJob> pendingJobs,
        bool automaticEnabled,
        Guid? activeRun,
        IReadOnlySet<Guid>? skipped,
        GetHealthCheckUpcomingRequest request,
        DateTimeOffset now)
    {
        var horizon = now.AddHours(24);
        var classified = new List<ClassifiedFile>();
        foreach (var file in candidates)
        {
            var hasPending = pendingJobs.TryGetValue(file.Id, out var job);
            if (!hasPending && (!automaticEnabled || skipped?.Contains(file.Id) == true)) continue;
            if (!hasPending && file.NextHealthCheck > horizon) continue;

            var groupKey = (file.NzbBlobId ?? file.Id).ToString("D");
            if (hasPending)
            {
                var isActive = activeRun is { } run && job!.RunId == run;
                classified.Add(new ClassifiedFile(
                    file, groupKey, IsDueNow: true,
                    Priority: isActive ? 0 : job!.Manual ? 1 : 2,
                    Status: isActive ? "Checking" : job!.Manual ? "Manual" : "Queued",
                    RequestedAt: job!.RequestedAt));
            }
            else if (file.NextHealthCheck is null)
            {
                classified.Add(new ClassifiedFile(
                    file, groupKey, IsDueNow: true, Priority: 3, Status: "Initial", RequestedAt: long.MaxValue));
            }
            else if (file.NextHealthCheck <= now)
            {
                classified.Add(new ClassifiedFile(
                    file, groupKey, IsDueNow: true, Priority: 4, Status: "Due", RequestedAt: long.MaxValue));
            }
            else
            {
                classified.Add(new ClassifiedFile(
                    file, groupKey, IsDueNow: false, Priority: 5, Status: "Upcoming", RequestedAt: long.MaxValue));
            }
        }

        var dueNow = Summarize(classified.Where(x => x.IsDueNow));
        var next24Hours = Summarize(classified.Where(x => !x.IsDueNow));
        var scoped = request.Scope == "due"
            ? classified.Where(x => x.IsDueNow)
            : classified;

        var grouped = scoped
            .GroupBy(x => x.GroupKey, StringComparer.Ordinal)
            .Select(group =>
            {
                var ordered = group
                    .OrderBy(x => x.Priority)
                    .ThenBy(x => x.RequestedAt)
                    .ThenBy(x => x.File.NextHealthCheck ?? DateTimeOffset.MinValue)
                    .ThenByDescending(x => x.File.ReleaseDate ?? DateTimeOffset.MinValue)
                    .ThenBy(x => x.File.Id)
                    .ToList();
                var lead = ordered[0];
                var nextCheckAt = lead.Status is "Due" or "Upcoming"
                    ? lead.File.NextHealthCheck
                    : null;
                return new
                {
                    lead.Priority,
                    lead.RequestedAt,
                    SortNext = lead.File.NextHealthCheck ?? DateTimeOffset.MinValue,
                    SortRelease = lead.File.ReleaseDate ?? DateTimeOffset.MinValue,
                    Item = new GetHealthCheckUpcomingResponse.UpcomingNzbItem
                    {
                        GroupKey = group.Key,
                        Path = lead.File.Path,
                        FileCount = ordered.Count,
                        DueFileCount = ordered.Count(x => x.IsDueNow),
                        TotalBytes = ordered.Sum(x => x.File.FileSize ?? 0L),
                        Status = lead.Status,
                        NextCheckAt = nextCheckAt,
                    },
                };
            })
            .ToList();

        var items = request.SummaryOnly
            ? []
            : grouped
                .OrderBy(x => x.Priority)
                .ThenBy(x => x.RequestedAt)
                .ThenBy(x => x.SortNext)
                .ThenByDescending(x => x.SortRelease)
                .ThenBy(x => x.Item.GroupKey, StringComparer.Ordinal)
                .Skip(request.Offset)
                .Take(request.PageSize)
                .Select(x => x.Item)
                .ToList();

        return new GetHealthCheckUpcomingResponse
        {
            AutomaticEnabled = automaticEnabled,
            DueNow = dueNow,
            Next24Hours = next24Hours,
            TotalCount = grouped.Count,
            Items = items,
        };
    }

    private static GetHealthCheckUpcomingResponse.BucketSummary Summarize(IEnumerable<ClassifiedFile> files)
    {
        var nzbs = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        var bytes = 0L;
        foreach (var entry in files)
        {
            nzbs.Add(entry.GroupKey);
            count++;
            bytes += entry.File.FileSize ?? 0L;
        }
        return new GetHealthCheckUpcomingResponse.BucketSummary(nzbs.Count, count, bytes);
    }

    private sealed record ClassifiedFile(
        FileCandidate File, string GroupKey, bool IsDueNow, int Priority, string Status, long RequestedAt);

    protected override async Task<IActionResult> HandleRequest()
    {
        var request = new GetHealthCheckUpcomingRequest(HttpContext);
        var automaticEnabled = HealthCheckOptions.Read(config).Enabled;
        var response = await QueryAsync(
            dbClient, automaticEnabled, coordinator.ActiveRun, linkFilter?.CachedSkipped, request, DateTimeOffset.UtcNow)
            .ConfigureAwait(false);
        return Ok(response);
    }
}
