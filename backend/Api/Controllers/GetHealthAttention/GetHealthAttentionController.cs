using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Services;

namespace NzbWebDAV.Api.Controllers.GetHealthAttention;

[ApiController]
[Route("api/get-health-attention")]
public class GetHealthAttentionController(DavDatabaseClient dbClient, HealthCheckLinkFilter? linkFilter = null) : BaseApiController
{
    protected override async Task<IActionResult> HandleRequest()
    {
        var count = await HealthCheckQueries.IssueResults(dbClient.Ctx.HealthCheckResults, linkFilter?.CachedSkipped)
            .CountAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return Ok(new GetHealthAttentionResponse { Count = count });
    }
}
