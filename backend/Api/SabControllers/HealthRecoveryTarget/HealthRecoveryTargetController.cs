using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Extensions;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Api.SabControllers.HealthRecoveryTarget;

/// <summary>Scoped proof exchange: the selected Arr downloader must reach this recovery database.</summary>
public sealed class HealthRecoveryTargetController(HttpContext context, DavDatabaseClient db, ConfigManager config)
    : SabApiController.BaseController(context, config)
{
    // Only this read-only mode accepts a scoped proof in place of the general API key.
    protected override bool RequiresAuthentication => false;

    protected override async Task<IActionResult> Handle()
    {
        if (!Guid.TryParse(context.GetQueryParam("runId"), out var runId))
            throw new BadHttpRequestException("A recovery run ID is required.");
        var challenge = context.GetQueryParam("challenge");
        if (!HealthRecoveryTargetProof.IsChallenge(challenge)
            || !HealthRecoveryTargetProof.Matches(HealthRecoveryTargetProof.Request(config.GetApiKey(), runId, challenge!),
                context.Request.Headers[HealthRecoveryTargetProof.RequestHeader].ToString()))
            throw new UnauthorizedAccessException("A valid recovery discovery proof is required.");
        var exists = await db.Ctx.HealthRecoveries.AnyAsync(x => x.RunId == runId
            && (x.State == "Queued" || x.State == "Searching"), context.RequestAborted);
        return Ok(new { Status = exists, RunId = exists ? runId.ToString() : null,
            Proof = exists ? HealthRecoveryTargetProof.Response(config.GetApiKey(), runId, challenge!) : null });
    }
}
