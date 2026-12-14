using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;

namespace NzbWebDAV.Api.Controllers.HealthRechecks;

[ApiController]
[Route("api/health-rechecks")]
public sealed class HealthRechecksController(
    DavDatabaseClient db, ConfigManager config, HealthRecheckCoordinator coordinator, HealthCheckLinkFilter? linkFilter = null) : BaseApiController
{
    protected override async Task<IActionResult> HandleRequest()
    {
        var ct = HttpContext.RequestAborted;
        if (HttpMethods.IsGet(Request.Method))
        {
            var options = HealthCheckOptions.Read(config);
            var progressOnly = string.Equals(Request.Query["progressOnly"], "true", StringComparison.OrdinalIgnoreCase);
            Guid[] Ids(string key)
            {
                var values = Request.Query[key].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
                if (values.Length > 100 || values.Any(value => !Guid.TryParse(value, out var id) || id == Guid.Empty))
                    throw new BadHttpRequestException($"Provide at most 100 valid IDs for {key}.");
                return values.Select(Guid.Parse).Distinct().ToArray();
            }
            var runIds = Ids("runIds");
            var itemIds = Ids("itemIds");
            var visible = db.Ctx.HealthCheckJobs.AsNoTracking();
            if (linkFilter?.CachedSkipped is { Count: > 0 } skipped)
            {
                var excluded = skipped.ToArray();
                visible = visible.Where(job => !excluded.Contains(job.DavItemId));
            }
            var targeted = visible.Where(job => runIds.Contains(job.RunId));
            // The caller already knows the owning files; use their primary keys for lightweight polling.
            if (itemIds.Length > 0) targeted = targeted.Where(job => itemIds.Contains(job.DavItemId));
            var jobs = runIds.Length > 0 ? await targeted.ToListAsync(ct).ConfigureAwait(false)
                : progressOnly ? new List<HealthCheckJob>() : await visible
                .OrderByDescending(x => x.State == "Pending").ThenByDescending(x => x.RequestedAt)
                .Take(100).ToListAsync(ct).ConfigureAwait(false);
            var active = coordinator.ActiveRun;
            // The running check may be older than the paged queue snapshot.
            var activeJob = active is { } activeRun
                ? await db.Ctx.HealthCheckJobs.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.RunId == activeRun && x.State == "Pending", ct)
                    .ConfigureAwait(false)
                : null;
            var progress = activeJob is null ? null : coordinator.Progress(activeJob.RunId);
            return Ok(new
            {
                Status = true,
                AutomaticEnabled = options.Enabled,
                options.Connections,
                options.WindowEnabled,
                WindowStart = options.Start.ToString("HH:mm"),
                WindowEnd = options.End.ToString("HH:mm"),
                Timezone = options.TimeZone.Id,
                NextOpening = options.NextOpening(DateTimeOffset.UtcNow),
                SchedulerState = coordinator.PauseReason(false, false, options) ?? "Ready",
                PendingCount = progressOnly ? 0 : await visible.CountAsync(x => x.State == "Pending", ct),
                ActiveJob = activeJob is null ? null : new
                {
                    activeJob.DavItemId, activeJob.RunId, activeJob.Path,
                    CheckedSegments = progress?.Checked ?? activeJob.CheckedSegments,
                    TotalSegments = progress?.Total ?? activeJob.TotalSegments,
                    SavedSegments = activeJob.CheckedSegments,
                    StatusText = coordinator.PauseReason(activeJob.Manual, activeJob.OverrideWindow, options)
                        ?? "Checking",
                },
                Jobs = jobs.Select(j => new
                {
                    j.DavItemId, j.RunId, j.Path, j.RequestedAt, j.State, j.Manual, j.OverrideWindow,
                    j.CheckedSegments, j.TotalSegments, j.Result, j.Message,
                    StatusText = j.State != "Pending" ? j.State
                        : coordinator.PauseReason(j.Manual, j.OverrideWindow, options)
                            ?? (j.RunId == active ? "Checking" : "Queued"),
                }),
            });
        }

        var request = await Request.ReadFromJsonAsync<Command>(ct).ConfigureAwait(false)
            ?? throw new BadHttpRequestException("A recheck request is required.");
        Validate(request);
        var ids = request.ItemIds.Distinct().ToArray();
        if (request.Action == "enqueue" && linkFilter is not null)
        {
            var skipped = await linkFilter.GetSkippedAsync(ct);
            ids = ids.Where(id => !skipped.Contains(id)).ToArray();
            if (ids.Length == 0) throw new BadHttpRequestException("The selected files are no longer linked in the library.");
        }
        await coordinator.Mutation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var items = await HealthCheckService.GetHealthCheckQueueItemsQuery(db)
                .Where(x => ids.Contains(x.Id)).ToListAsync(ct).ConfigureAwait(false);
            if (request.Action == "enqueue" && items.Count != ids.Length)
                throw new BadHttpRequestException("Select existing mounted Usenet files. Directories and download-history copies cannot be rechecked.");
            var jobs = await db.Ctx.HealthCheckJobs.Where(x => ids.Contains(x.DavItemId))
                .ToDictionaryAsync(x => x.DavItemId, ct).ConfigureAwait(false);
            var changed = 0;
            foreach (var id in ids)
            {
                jobs.TryGetValue(id, out var job);
                if (request.Action == "enqueue")
                {
                    if (job?.State == "Pending")
                    {
                        // Promote existing work without discarding its saved checkpoint or run identity.
                        // Repeated requests remain idempotent and cannot withdraw a window override.
                        if (job.Manual && (!request.RunNow || job.OverrideWindow)) continue;
                        job.Manual = true;
                        job.OverrideWindow |= request.RunNow;
                        job.Revision++;
                    }
                    else
                    {
                        if (job is null)
                        {
                            job = new HealthCheckJob { DavItemId = id };
                            db.Ctx.HealthCheckJobs.Add(job);
                            jobs.Add(id, job);
                        }
                        HealthCheckService.ResetJob(job, items.Single(x => x.Id == id).Path, true, request.RunNow);
                    }
                }
                else
                {
                    // Run identity makes stale browser buttons harmless.
                    if (job is null || job.State != "Pending" || job.RunId != request.RunId) continue;
                    job.Revision++;
                    if (request.Action == "cancel")
                    {
                        job.State = "Cancelled";
                        job.Message = "Cancelled by user. File retained.";
                        var item = items.SingleOrDefault(x => x.Id == id);
                        if (item is not null) item.NextHealthCheck = DateTimeOffset.UtcNow.AddDays(1);
                    }
                    else job.OverrideWindow = true;
                }
                changed++;
            }
            await db.Ctx.SaveChangesAsync(ct).ConfigureAwait(false);
            if (request.Action == "cancel" && request.RunId is { } runId) coordinator.Cancel(runId);
            return Ok(new { Status = true, Changed = changed,
                Jobs = jobs.Values.Select(job => new { job.DavItemId, job.RunId, job.State }).ToArray() });
        }
        finally { coordinator.Mutation.Release(); }
    }

    internal static void Validate(Command request)
    {
        if (request.Action is not ("enqueue" or "cancel" or "run-now"))
            throw new BadHttpRequestException("Unknown recheck action.");
        if (request.ItemIds is null || request.ItemIds.Length is < 1 or > 100
            || request.ItemIds.Any(id => id == Guid.Empty))
            throw new BadHttpRequestException("Select between 1 and 100 files.");
        if (request.Action != "enqueue" && (request.ItemIds.Length != 1 || request.RunId is null))
            throw new BadHttpRequestException("A single file and its run ID are required.");
    }

    public sealed record Command(string Action, Guid[] ItemIds, Guid? RunId = null, bool RunNow = false);
}
