using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Tasks;
using NzbWebDAV.Websocket;

namespace NzbWebDAV.Api.Controllers.RemoveUnlinkedFiles;

[ApiController]
[Route("api/remove-unlinked-files")]
public class RemoveUnlinkedFilesController(
    ConfigManager configManager,
    WebsocketManager websocketManager
) : BaseApiController
{
    protected override IReadOnlySet<string>? AllowedMethods =>
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "POST" };

    protected override async Task<IActionResult> HandleRequest()
    {
        if (!Guid.TryParse(Request.Query["runId"], out var runId))
            throw new BadHttpRequestException("A valid reviewed dry-run ID is required.");

        var confirmed = Request.Query["confirmMostlyUnlinked"] == "1";
        var task = new RemoveUnlinkedFilesTask(
            configManager, websocketManager, RemoveUnlinkedFilesMode.ManualDeleteReviewed, runId, confirmed);
        var executed = await task.Execute().ConfigureAwait(false);
        if (!executed)
            return StatusCode(StatusCodes.Status409Conflict,
                new { status = false, error = "Another maintenance task is already running." });
        if (!task.Succeeded)
            return StatusCode(StatusCodes.Status409Conflict, new
            {
                status = false,
                error = task.ErrorMessage ?? "The reviewed dry-run could not be processed.",
                run = task.SnapshotReport is null ? null : UnlinkedCleanupRunResponse.From(task.SnapshotReport),
            });

        return Ok(new { status = true, run = UnlinkedCleanupRunResponse.From(task.SnapshotReport!) });
    }
}
