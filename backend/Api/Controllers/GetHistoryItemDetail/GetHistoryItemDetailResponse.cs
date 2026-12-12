using System.Text.Json.Serialization;
using NzbWebDAV.Api.Controllers.GetWatchdogEntries;

namespace NzbWebDAV.Api.Controllers.GetHistoryItemDetail;

public class GetHistoryItemDetailResponse : BaseApiResponse
{
    [JsonPropertyName("item")]
    public required ItemDetailDto Item { get; init; }

    public class ItemDetailDto
    {
        [JsonPropertyName("id")] public required string Id { get; init; }
        [JsonPropertyName("jobName")] public required string JobName { get; init; }
        [JsonPropertyName("fileName")] public required string FileName { get; init; }
        [JsonPropertyName("category")] public required string Category { get; init; }
        [JsonPropertyName("displayCategory")] public required string DisplayCategory { get; init; }
        [JsonPropertyName("status")] public required string Status { get; init; }
        [JsonPropertyName("sizeBytes")] public required long SizeBytes { get; init; }
        [JsonPropertyName("createdAtUnix")] public required long CreatedAtUnix { get; init; }
        [JsonPropertyName("downloadTimeSeconds")] public required int DownloadTimeSeconds { get; init; }
        [JsonPropertyName("prepDurationMs")] public int? PrepDurationMs { get; init; }
        [JsonPropertyName("healthDurationMs")] public int? HealthDurationMs { get; init; }
        [JsonPropertyName("healthWaitDurationMs")] public int? HealthWaitDurationMs { get; init; }
        [JsonPropertyName("failMessage")] public string? FailMessage { get; init; }
        [JsonPropertyName("indexer")] public string? Indexer { get; init; }
        [JsonPropertyName("nzbBlobId")] public string? NzbBlobId { get; init; }
        [JsonPropertyName("lastPlayedAtUnix")] public long? LastPlayedAtUnix { get; init; }
        [JsonPropertyName("mountPath")] public string? MountPath { get; init; }
        [JsonPropertyName("explorePath")] public string? ExplorePath { get; init; }
        [JsonPropertyName("health")] public HealthSummaryDto? Health { get; init; }
        [JsonPropertyName("files")] public required List<MountedFileDto> Files { get; init; }
        [JsonPropertyName("totalFileCount")] public required int TotalFileCount { get; init; }
        [JsonPropertyName("totalMountedSizeBytes")] public required long TotalMountedSizeBytes { get; init; }
        [JsonPropertyName("reads")] public ReadsSummaryDto? Reads { get; init; }
        [JsonPropertyName("watchdogClickId")] public string? WatchdogClickId { get; init; }
        [JsonPropertyName("watchdogAttempts")] public required List<GetWatchdogEntriesResponse.EntryDto> WatchdogAttempts { get; init; }
    }

    public class HealthSummaryDto
    {
        [JsonPropertyName("status")] public required string Status { get; init; }
        [JsonPropertyName("lastCheckUnix")] public long? LastCheckUnix { get; init; }
        [JsonPropertyName("nextCheckUnix")] public long? NextCheckUnix { get; init; }
        [JsonPropertyName("unhealthyFileCount")] public required int UnhealthyFileCount { get; init; }
        [JsonPropertyName("recheckItemIds")] public required List<string> RecheckItemIds { get; init; }
    }

    public class MountedFileDto
    {
        [JsonPropertyName("id")] public required string Id { get; init; }
        [JsonPropertyName("name")] public required string Name { get; init; }
        [JsonPropertyName("path")] public required string Path { get; init; }
        [JsonPropertyName("sizeBytes")] public required long SizeBytes { get; init; }
        [JsonPropertyName("subType")] public required string SubType { get; init; }
        [JsonPropertyName("lastHealthCheckUnix")] public long? LastHealthCheckUnix { get; init; }
        [JsonPropertyName("nextHealthCheckUnix")] public long? NextHealthCheckUnix { get; init; }
        [JsonPropertyName("streamUrl")] public string? StreamUrl { get; init; }
    }

    public class ReadsSummaryDto
    {
        [JsonPropertyName("count")] public required int Count { get; init; }
        [JsonPropertyName("lastReadAtUnix")] public long? LastReadAtUnix { get; init; }
        [JsonPropertyName("totalBytesServed")] public required long TotalBytesServed { get; init; }
        [JsonPropertyName("lastClient")] public string? LastClient { get; init; }
    }
}
