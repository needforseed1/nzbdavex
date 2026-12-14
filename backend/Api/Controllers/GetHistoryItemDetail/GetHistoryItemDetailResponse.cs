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
        [JsonPropertyName("kind")] public string? Kind { get; init; }
        [JsonPropertyName("encrypted")] public bool? Encrypted { get; init; }
        [JsonPropertyName("segmentCount")] public int? SegmentCount { get; init; }
        [JsonPropertyName("releaseDateUnix")] public long? ReleaseDateUnix { get; init; }
        [JsonPropertyName("mountPath")] public string? MountPath { get; init; }
        [JsonPropertyName("mountPaths")] public List<string> MountPaths { get; init; } = [];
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
        [JsonPropertyName("scope")] public string? Scope { get; init; }
        [JsonPropertyName("checkedArticles")] public int? CheckedArticles { get; init; }
        [JsonPropertyName("totalArticles")] public int? TotalArticles { get; init; }
        [JsonPropertyName("lastCheckUnix")] public long? LastCheckUnix { get; init; }
        [JsonPropertyName("nextCheckUnix")] public long? NextCheckUnix { get; init; }
        [JsonPropertyName("unhealthyFileCount")] public required int UnhealthyFileCount { get; init; }
        [JsonPropertyName("recheckItemIds")] public required List<string> RecheckItemIds { get; init; }
        [JsonPropertyName("repairResultId")] public string? RepairResultId { get; init; }
        [JsonPropertyName("canRepairViaArr")] public bool CanRepairViaArr { get; init; }
        [JsonPropertyName("history")] public List<HealthHistoryEntryDto> History { get; init; } = [];
    }

    public class HealthHistoryEntryDto
    {
        [JsonPropertyName("id")] public required string Id { get; init; }
        [JsonPropertyName("createdAtUnix")] public required long CreatedAtUnix { get; init; }
        [JsonPropertyName("result")] public required string Result { get; init; }
        [JsonPropertyName("repairStatus")] public required string RepairStatus { get; init; }
        [JsonPropertyName("message")] public string? Message { get; init; }
        [JsonPropertyName("durationMs")] public long? DurationMs { get; init; }
        [JsonPropertyName("checkedSegments")] public int? CheckedSegments { get; init; }
        [JsonPropertyName("totalSegments")] public int? TotalSegments { get; init; }
        [JsonPropertyName("manual")] public bool Manual { get; init; }
    }

    public class MountedFileDto
    {
        [JsonPropertyName("id")] public required string Id { get; init; }
        [JsonPropertyName("name")] public required string Name { get; init; }
        [JsonPropertyName("path")] public required string Path { get; init; }
        [JsonPropertyName("sizeBytes")] public required long SizeBytes { get; init; }
        [JsonPropertyName("subType")] public required string SubType { get; init; }
        [JsonPropertyName("segmentCount")] public int? SegmentCount { get; init; }
        [JsonPropertyName("encrypted")] public bool? Encrypted { get; init; }
        [JsonPropertyName("idPath")] public string? IdPath { get; init; }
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
        [JsonPropertyName("medianFirstByteMs")] public int? MedianFirstByteMs { get; init; }
        [JsonPropertyName("recent")] public List<ReadSessionEntryDto> Recent { get; init; } = [];
    }

    public class ReadSessionEntryDto
    {
        [JsonPropertyName("id")] public required string Id { get; init; }
        [JsonPropertyName("endedAtUnix")] public required long EndedAtUnix { get; init; }
        [JsonPropertyName("source")] public required string Source { get; init; }
        [JsonPropertyName("bytesServed")] public required long BytesServed { get; init; }
        [JsonPropertyName("firstByteMs")] public int? FirstByteMs { get; init; }
        [JsonPropertyName("durationMs")] public required int DurationMs { get; init; }
        [JsonPropertyName("endReason")] public required string EndReason { get; init; }
    }
}
