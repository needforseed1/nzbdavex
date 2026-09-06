using Microsoft.AspNetCore.Http;
using NzbWebDAV.Extensions;

namespace NzbWebDAV.Api.Controllers.GetHealthCheckQueue;

public class GetHealthCheckQueueRequest
{
    public int PageSize { get; init; } = 20;
    public int Offset { get; init; }
    public bool IncludeSuccessful { get; init; }
    public string Search { get; init; } = "";
    public CancellationToken CancellationToken { get; init; }

    public GetHealthCheckQueueRequest(HttpContext context)
    {
        var pageSizeParam = context.GetQueryParam("pageSize");
        CancellationToken = context.RequestAborted;
        IncludeSuccessful = string.Equals(context.GetQueryParam("includeSuccessful"), "true", StringComparison.OrdinalIgnoreCase);
        Search = context.GetQueryParam("search")?.Trim() ?? "";
        if (Search.Length > 200) throw new BadHttpRequestException("Search is too long");
        var offsetParam = context.GetQueryParam("offset");
        if (offsetParam is not null)
        {
            if (!int.TryParse(offsetParam, out var offset) || offset < 0)
                throw new BadHttpRequestException("Invalid offset");
            Offset = offset;
        }

        if (pageSizeParam is not null)
        {
            var isValidStartParam = int.TryParse(pageSizeParam, out int pageSize);
            if (!isValidStartParam || pageSize is < 1 or > 100) throw new BadHttpRequestException("pageSize must be between 1 and 100");
            PageSize = pageSize;
        }
    }
}
