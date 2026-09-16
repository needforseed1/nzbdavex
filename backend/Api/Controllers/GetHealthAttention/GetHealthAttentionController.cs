using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;

namespace NzbWebDAV.Api.Controllers.GetHealthAttention;

[ApiController]
[Route("api/get-health-attention")]
public class GetHealthAttentionController(DavDatabaseClient dbClient) : BaseApiController
{
    protected override async Task<IActionResult> HandleRequest()
    {
        var count = await HealthCheckQueries.IssueResults(dbClient.Ctx.HealthCheckResults)
            .CountAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return Ok(new GetHealthAttentionResponse { Count = count });
    }
}
