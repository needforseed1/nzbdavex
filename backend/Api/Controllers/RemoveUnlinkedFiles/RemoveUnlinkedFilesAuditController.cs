using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NzbWebDAV.Database;
using NzbWebDAV.Tasks;

namespace NzbWebDAV.Api.Controllers.RemoveUnlinkedFiles;

[ApiController]
[Route("api/remove-unlinked-files/audit")]
public class RemoveUnlinkedFilesAuditController(
) : BaseApiController
{
    protected override IReadOnlySet<string>? AllowedMethods =>
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GET" };

    protected override async Task<IActionResult> HandleRequest()
    {
        if (!Guid.TryParse(Request.Query["runId"], out var runId))
            throw new BadHttpRequestException("A valid dry-run ID is required.");

        await using var dbContext = new DavDatabaseContext();
        var report = await UnlinkedFileCleanup.GetSnapshotReportAsync(
            dbContext, runId, HttpContext.RequestAborted).ConfigureAwait(false);
        return report is null
            ? NotFound(new { status = false, error = $"Dry-run {runId} does not exist." })
            : Ok(new { status = true, run = UnlinkedCleanupRunResponse.From(report) });
    }
}
