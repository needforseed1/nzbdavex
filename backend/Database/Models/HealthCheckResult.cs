using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using System.Text.Json.Serialization;
using NzbWebDAV.Services;

namespace NzbWebDAV.Database.Models;

public class HealthCheckResult
{
    public Guid Id { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public Guid DavItemId { get; init; }
    public string Path { get; init; }
    public HealthResult Result { get; init; }
    public RepairAction RepairStatus { get; set; }
    public string? Message { get; set; }
    [JsonIgnore]
    public string? DetailsJson { get; init; }

    [NotMapped]
    public HealthCheckDetails? Details
    {
        get
        {
            if (string.IsNullOrEmpty(DetailsJson)) return null;
            try { return JsonSerializer.Deserialize<HealthCheckDetails>(DetailsJson); }
            catch (JsonException) { return null; }
        }
        init => DetailsJson = value is null ? null : JsonSerializer.Serialize(value);
    }

    public enum HealthResult
    {
        Healthy = 0,
        Unhealthy = 1,
        Unverified = 2,
    }

    public enum RepairAction
    {
        None = 0,
        Repaired = 1,
        Deleted = 2,
        ActionNeeded = 3,
        Replaced = 4, // Confirmed replacement of this file or its NZB, not an availability verdict.
    }
}

/// <summary>Immutable facts from the completed attempt, independent of subsequent jobs.</summary>
public sealed record HealthCheckDetails
{
    public long DurationMs { get; init; }
    // Saved contiguous verified prefix, not the number of articles examined by parallel lanes.
    public int CheckedSegments { get; init; }
    public int TotalSegments { get; init; }
    public int ConnectionLimit { get; init; }
    public bool Manual { get; init; }
    public int ResumedFrom { get; init; }
    public string? MissingArticleId { get; init; }
    public string[] MissingArticleIds { get; init; } = [];
    public bool ScanComplete { get; init; }
    // The scan stopped once enough missing articles were confirmed; the count is a lower bound.
    public bool StoppedAtDamageThreshold { get; init; }
    public string? ErrorType { get; init; }
    public IReadOnlyList<BackgroundHealthProviderDiagnostics> Providers { get; init; } = [];
}
