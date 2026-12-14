using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Services;

namespace NzbWebDAV.Api.Controllers.GetHealthCheckQueue;

[ApiController]
[Route("api/get-health-check-queue")]
public class GetHealthCheckQueueController(DavDatabaseClient dbClient, HealthCheckLinkFilter? linkFilter = null) : BaseApiController
{
    private async Task<GetHealthCheckQueueResponse> GetHealthCheckQueue(GetHealthCheckQueueRequest request)
    {
        var checkable = HealthCheckService.GetHealthCheckQueueItemsQuery(dbClient);
        if (linkFilter?.CachedSkipped is { Count: > 0 } skipped)
        {
            var ids = skipped.ToArray();
            checkable = checkable.Where(x => !ids.Contains(x.Id));
        }
        var query = HealthCheckQueries.VisibleFiles(checkable,
            dbClient.Ctx.HealthCheckResults, request.IncludeSuccessful);
        if (request.Search.Length > 0) query = query.Where(x => x.Path.Contains(request.Search));
        var total = await query.CountAsync(request.CancellationToken).ConfigureAwait(false);
        var davItems = await query.OrderBy(x => x.NextHealthCheck).ThenByDescending(x => x.ReleaseDate).ThenBy(x => x.Id)
            .Skip(request.Offset)
            .Take(request.PageSize)
            .ToListAsync(request.CancellationToken).ConfigureAwait(false);

        var uncheckedCount = await checkable
            .Where(x => x.NextHealthCheck == null)
            .CountAsync().ConfigureAwait(false);

        return new GetHealthCheckQueueResponse()
        {
            UncheckedCount = uncheckedCount,
            TotalCount = total,
            Items = davItems.Select(x => new GetHealthCheckQueueResponse.HealthCheckQueueItem()
            {
                Id = x.Id.ToString(),
                Name = x.Name,
                Path = x.Path,
                ReleaseDate = x.ReleaseDate,
                LastHealthCheck = x.LastHealthCheck,
                NextHealthCheck = x.NextHealthCheck,
            }).ToList(),
        };
    }

    protected override async Task<IActionResult> HandleRequest()
    {
        var request = new GetHealthCheckQueueRequest(HttpContext);
        var response = await GetHealthCheckQueue(request).ConfigureAwait(false);
        return Ok(response);
    }
}
