using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Tasks;
using NzbWebDAV.Websocket;

namespace NzbWebDAV.Api.Controllers.RemoveUnlinkedFiles;

[ApiController]
[Route("api/remove-unlinked-files/dry-run")]
public class RemoveUnlinkedFilesDryRunController(
    ConfigManager configManager,
    WebsocketManager websocketManager
) : BaseApiController
{
    protected override IReadOnlySet<string>? AllowedMethods =>
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "POST" };

    protected override async Task<IActionResult> HandleRequest()
    {
        var task = new RemoveUnlinkedFilesTask(
            configManager, websocketManager, RemoveUnlinkedFilesMode.ManualDryRun);
        var executed = await task.Execute().ConfigureAwait(false);
        if (!executed)
            return StatusCode(StatusCodes.Status409Conflict,
                new { status = false, error = "Another maintenance task is already running." });
        if (!task.Succeeded || task.SnapshotReport is null)
            return BadRequest(new { status = false, error = task.ErrorMessage ?? "The dry-run did not complete." });

        return Ok(new { status = true, run = UnlinkedCleanupRunResponse.From(task.SnapshotReport) });
    }
}
