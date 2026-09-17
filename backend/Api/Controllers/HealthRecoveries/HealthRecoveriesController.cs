using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;

namespace NzbWebDAV.Api.Controllers.HealthRecoveries;

[ApiController]
[Route("api/health-recoveries")]
public sealed class HealthRecoveriesController(DavDatabaseClient db, HealthRecoveryService recovery) : BaseApiController
{
    protected override async Task<IActionResult> HandleRequest()
    {
        var ct = HttpContext.RequestAborted;
        if (HttpMethods.IsGet(Request.Method))
        {
            if (Request.Query.ContainsKey("previewResultId"))
            {
                if (!Guid.TryParse(Request.Query["previewResultId"], out var resultId) || resultId == Guid.Empty)
                    throw new BadHttpRequestException("A valid failed health result ID is required.");
                return Ok(new { Status = true, Preview = await recovery.PreviewAsync(db.Ctx, resultId, ct) });
            }
            var values = Request.Query["itemIds"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (values.Length > 100 || values.Any(x => !Guid.TryParse(x, out _)))
                throw new BadHttpRequestException("Provide at most 100 file IDs.");
            var ids = values.Select(Guid.Parse).Distinct().ToArray();
            var files = await db.Ctx.Items.AsNoTracking().Where(x => ids.Contains(x.Id))
                .Select(x => new { x.Id, x.NzbBlobId }).ToDictionaryAsync(x => x.Id, ct);
            var savedSources = await db.Ctx.HealthRecoveries.AsNoTracking().Where(x => ids.Contains(x.DavItemId))
                .Select(x => x.SourceNzbId).ToListAsync(ct);
            var nzbIds = files.Values.Select(x => x.NzbBlobId).Concat(savedSources).OfType<Guid>().Distinct().ToArray();
            var jobs = await db.Ctx.HealthRecoveries.AsNoTracking().Where(x => ids.Contains(x.DavItemId)
                || (x.SourceNzbId != null && nzbIds.Contains(x.SourceNzbId.Value))).ToListAsync(ct);
            var owners = new List<(Guid Id, HealthRecovery Job)>();
            foreach (var id in ids)
            {
                var nzbId = files.GetValueOrDefault(id)?.NzbBlobId;
                var group = nzbId is not null ? jobs.FirstOrDefault(x => x.SourceNzbId == nzbId && x.Scope != "Episode") : null;
                var current = jobs.FirstOrDefault(x => x.DavItemId == id) ?? group;
                if (current is not null) owners.Add((id, current));
            }
            // A grouped issue row can represent several independent episode repairs. Preserve
            // requested-file aliases for older clients and also expose every job's real owner.
            var views = owners.Select(x => View(x.Job, x.Id)).Concat(jobs
                .Where(job => owners.All(x => x.Id != job.DavItemId)).Select(job => View(job))).ToArray();
            return Ok(new { Status = true, Items = views });
        }
        Command command;
        try
        {
            command = await Request.ReadFromJsonAsync<Command>(ct)
                ?? throw new BadHttpRequestException("A recovery request is required.");
        }
        catch (JsonException)
        {
            throw new BadHttpRequestException("A valid recovery request with file result IDs is required.");
        }
        if (command.Action == "dismiss")
        {
            if (command.PreviousRunId is not { } runId)
                throw new BadHttpRequestException("The replacement run ID is required for dismissal.");
            var dismissed = await recovery.DismissAsync(db.Ctx, command.ResultId, runId, ct);
            return Ok(new { Status = true, Dismissed = dismissed });
        }
        if (command.Action is not null)
            throw new BadHttpRequestException("Unknown recovery action.");

        var jobsCreated = await recovery.EnqueueBatchAsync(db.Ctx, command.ResultId, command.ResultIds,
            command.Scope, command.PreviousRunId, ct);
        var items = jobsCreated.Select(job => View(job)).ToArray();
        return Ok(new { Status = true, Recovery = items.FirstOrDefault(), Items = items });
    }

    internal static object View(HealthRecovery job, Guid? itemId = null) => new
    {
        DavItemId = itemId ?? job.DavItemId, job.SourceNzbId, job.Scope, job.ResultId, job.RunId, job.State, job.Message, job.ReleaseTitle,
        CanRetry = HealthRecovery.CanRetry(job.State), CanDismiss = HealthRecovery.CanDismiss(job.State),
    };

    public sealed record Command(Guid ResultId, Guid? PreviousRunId = null, string? Scope = null,
        IReadOnlyList<Guid>? ResultIds = null, string? Action = null);
}
