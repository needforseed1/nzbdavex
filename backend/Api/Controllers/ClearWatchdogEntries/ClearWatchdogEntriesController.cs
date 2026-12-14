using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;

namespace NzbWebDAV.Api.Controllers.ClearWatchdogEntries;

[ApiController]
[Route("api/clear-watchdog-entries")]
public class ClearWatchdogEntriesController(DavDatabaseClient dbClient) : BaseApiController
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private sealed class RequestBody
    {
        [JsonPropertyName("clickIds")]
        public List<string>? ClickIds { get; init; }
    }

    protected override async Task<IActionResult> HandleRequest()
    {
        IReadOnlyCollection<Guid>? clickIds = null;
        if (HttpContext.Request.ContentLength is > 0
            || HttpContext.Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            using var reader = new StreamReader(HttpContext.Request.Body);
            var raw = await reader.ReadToEndAsync(HttpContext.RequestAborted).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                RequestBody? body;
                try
                {
                    body = JsonSerializer.Deserialize<RequestBody>(raw, JsonOptions);
                }
                catch (JsonException)
                {
                    throw new BadHttpRequestException("Invalid request body.");
                }

                if (body?.ClickIds is null || body.ClickIds.Count == 0)
                    throw new BadHttpRequestException("clickIds must be a non-empty array.");

                var parsed = new List<Guid>(body.ClickIds.Count);
                foreach (var rawId in body.ClickIds)
                {
                    if (!Guid.TryParse(rawId, out var id))
                        throw new BadHttpRequestException($"Invalid clickId: {rawId}");
                    parsed.Add(id);
                }
                clickIds = parsed;
            }
        }

        var deleted = await DeleteAsync(dbClient.Ctx, clickIds, HttpContext.RequestAborted)
            .ConfigureAwait(false);

        return Ok(new ClearWatchdogEntriesResponse
        {
            Status = true,
            Deleted = deleted,
        });
    }

    internal static async Task<int> DeleteAsync(
        DavDatabaseContext ctx,
        IReadOnlyCollection<Guid>? clickIds,
        CancellationToken ct = default)
    {
        if (clickIds is null)
        {
            return await ctx.WatchdogEntries
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        if (clickIds.Count == 0) return 0;

        var idList = clickIds.Distinct().ToList();
        return await ctx.WatchdogEntries
            .Where(x => idList.Contains(x.ClickId)
                        || (x.QueueItemId != null && idList.Contains(x.QueueItemId.Value)))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
    }
}
