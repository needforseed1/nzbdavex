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
            var values = Request.Query["itemIds"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (values.Length > 100 || values.Any(x => !Guid.TryParse(x, out _)))
                throw new BadHttpRequestException("Provide at most 100 file IDs.");
            var ids = values.Select(Guid.Parse).Distinct().ToArray();
            var files = await db.Ctx.Items.AsNoTracking().Where(x => ids.Contains(x.Id))
                .Select(x => new { x.Id, x.NzbBlobId }).ToDictionaryAsync(x => x.Id, ct);
            var nzbIds = files.Values.Select(x => x.NzbBlobId).OfType<Guid>().Distinct().ToArray();
            var jobs = await db.Ctx.HealthRecoveries.AsNoTracking().Where(x => ids.Contains(x.DavItemId)
                || (x.SourceNzbId != null && nzbIds.Contains(x.SourceNzbId.Value))).ToListAsync(ct);
            var views = ids.Select(id =>
            {
                var nzbId = files.GetValueOrDefault(id)?.NzbBlobId;
                var group = nzbId is not null ? jobs.FirstOrDefault(x => x.SourceNzbId == nzbId) : null;
                var current = group ?? jobs.FirstOrDefault(x => x.DavItemId == id);
                return current is null ? null : View(current, id);
            }).OfType<object>();
            return Ok(new { Status = true, Items = views });
        }
        var command = await Request.ReadFromJsonAsync<Command>(ct)
            ?? throw new BadHttpRequestException("A recovery request is required.");
        var job = await recovery.EnqueueAsync(db.Ctx, command.ResultId, command.PreviousRunId, ct);
        var itemId = await db.Ctx.HealthCheckResults.Where(x => x.Id == command.ResultId).Select(x => x.DavItemId).SingleAsync(ct);
        return Ok(new { Status = true, Recovery = View(job, itemId) });
    }

    internal static object View(HealthRecovery job, Guid? itemId = null) => new
    {
        DavItemId = itemId ?? job.DavItemId, job.SourceNzbId, job.Scope, job.ResultId, job.RunId, job.State, job.Message, job.ReleaseTitle,
        CanRetry = HealthRecovery.CanRetry(job.State),
    };

    public sealed record Command(Guid ResultId, Guid? PreviousRunId = null);
}
