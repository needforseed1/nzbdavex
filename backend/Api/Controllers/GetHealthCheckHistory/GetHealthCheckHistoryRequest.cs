using Microsoft.AspNetCore.Http;
using NzbWebDAV.Extensions;

namespace NzbWebDAV.Api.Controllers.GetHealthCheckHistory;

public class GetHealthCheckHistoryRequest
{
    public int PageSize { get; init; } = 20;
    public bool IncludeSuccessful { get; init; }
    public bool RepairedOnly { get; init; }
    public bool SummaryOnly { get; init; }
    public bool CountOnly { get; init; }
    public bool IncludeStats { get; init; }
    public Guid? ResultId { get; init; }
    public int Offset { get; init; }
    public CancellationToken CancellationToken { get; init; }

    public GetHealthCheckHistoryRequest(HttpContext context)
    {
        var pageSizeParam = context.GetQueryParam("pageSize");
        CancellationToken = context.RequestAborted;
        IncludeSuccessful = string.Equals(context.GetQueryParam("includeSuccessful"), "true", StringComparison.OrdinalIgnoreCase);

        RepairedOnly = string.Equals(context.GetQueryParam("repairedOnly"), "true", StringComparison.OrdinalIgnoreCase);
        SummaryOnly = string.Equals(context.GetQueryParam("summaryOnly"), "true", StringComparison.OrdinalIgnoreCase);
        CountOnly = string.Equals(context.GetQueryParam("countOnly"), "true", StringComparison.OrdinalIgnoreCase);
        IncludeStats = !string.Equals(context.GetQueryParam("includeStats"), "false", StringComparison.OrdinalIgnoreCase);
        if (context.GetQueryParam("resultId") is { } resultIdParam)
        {
            if (!Guid.TryParse(resultIdParam, out var resultId) || resultId == Guid.Empty)
                throw new BadHttpRequestException("resultId must be a non-empty GUID");
            ResultId = resultId;
        }
        if (context.GetQueryParam("offset") is { } offsetParam)
        {
            if (!int.TryParse(offsetParam, out var offset) || offset < 0)
                throw new BadHttpRequestException("offset must be a non-negative integer");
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
