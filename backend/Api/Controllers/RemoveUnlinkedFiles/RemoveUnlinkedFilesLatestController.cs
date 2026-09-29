using Microsoft.AspNetCore.Mvc;
using NzbWebDAV.Database;
using NzbWebDAV.Tasks;

namespace NzbWebDAV.Api.Controllers.RemoveUnlinkedFiles;

/// <summary>
/// The most recent orphaned-file scan, manual or scheduled. Scheduled scans
/// never remove files, so this is where their report is reviewed.
/// </summary>
[ApiController]
[Route("api/remove-unlinked-files/latest")]
public class RemoveUnlinkedFilesLatestController(
) : BaseApiController
{
    protected override IReadOnlySet<string>? AllowedMethods =>
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GET" };

    protected override async Task<IActionResult> HandleRequest()
    {
        await using var dbContext = new DavDatabaseContext();
        var report = await UnlinkedFileCleanup.GetLatestSnapshotReportAsync(dbContext, HttpContext.RequestAborted)
            .ConfigureAwait(false);
        return Ok(new { status = true, run = report is null ? null : UnlinkedCleanupRunResponse.From(report) });
    }
}
