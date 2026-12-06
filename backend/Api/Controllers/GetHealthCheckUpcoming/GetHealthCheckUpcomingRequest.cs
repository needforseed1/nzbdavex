using Microsoft.AspNetCore.Http;
using NzbWebDAV.Extensions;

namespace NzbWebDAV.Api.Controllers.GetHealthCheckUpcoming;

public class GetHealthCheckUpcomingRequest
{
    public int PageSize { get; init; } = 30;
    public int Offset { get; init; }
    public bool SummaryOnly { get; init; }
    public string Scope { get; init; } = "24h";
    public CancellationToken CancellationToken { get; init; }

    public GetHealthCheckUpcomingRequest() { }

    public GetHealthCheckUpcomingRequest(HttpContext context)
    {
        CancellationToken = context.RequestAborted;
        SummaryOnly = string.Equals(context.GetQueryParam("summaryOnly"), "true", StringComparison.OrdinalIgnoreCase);

        var scopeParam = context.GetQueryParam("scope")?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(scopeParam))
        {
            if (scopeParam is not ("due" or "24h"))
                throw new BadHttpRequestException("scope must be 'due' or '24h'");
            Scope = scopeParam;
        }

        var offsetParam = context.GetQueryParam("offset");
        if (offsetParam is not null)
        {
            if (!int.TryParse(offsetParam, out var offset) || offset < 0)
                throw new BadHttpRequestException("Invalid offset");
            Offset = offset;
        }

        var pageSizeParam = context.GetQueryParam("pageSize");
        if (pageSizeParam is not null)
        {
            if (!int.TryParse(pageSizeParam, out var pageSize) || pageSize is < 1 or > 100)
                throw new BadHttpRequestException("pageSize must be between 1 and 100");
            PageSize = pageSize;
        }
    }
}
