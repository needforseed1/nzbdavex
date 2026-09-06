using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace NzbWebDAV.Utils;

internal readonly record struct HttpByteRange(long? Start, long? End, long? SuffixLength)
{
    public static HttpByteRange? Parse(HttpRequest request, string? etag = null, string? lastModified = null)
    {
        if (!HttpMethods.IsGet(request.Method) ||
            !RangeHeaderValue.TryParse(request.Headers.Range.ToString(), out var range) ||
            !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || range.Ranges.Count != 1)
            return null;

        var condition = request.Headers.IfRange.ToString().Trim();
        if (condition.Length > 0)
        {
            if (condition.StartsWith('"'))
            {
                if (!string.Equals(condition, etag, StringComparison.Ordinal)) return null;
            }
            else if (!HeaderUtilities.TryParseDate(condition, out var expected) ||
                     !HeaderUtilities.TryParseDate(lastModified, out var actual) || expected != actual)
                return null;
        }

        var part = range.Ranges.Single();
        return part.From is null ? new(null, null, part.To) : new(part.From, part.To, null);
    }

    public bool TryResolve(long length, out long start, out long end)
    {
        start = SuffixLength is { } suffix ? Math.Max(0, length - suffix) : Start ?? 0;
        end = Math.Min(End ?? length - 1, length - 1);
        // Positive suffixes are satisfiable even for an empty representation.
        return SuffixLength is { } size ? size > 0 : start < length && end >= start;
    }
}
