using System.Text.Json.Serialization;

namespace NzbWebDAV.Clients.RadarrSonarr.BaseModels;

public class ArrQueueRecord
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("protocol")]
    public string? Protocol { get; set; }

    [JsonPropertyName("downloadId")]
    public string? DownloadId { get; set; }

    [JsonPropertyName("downloadClient")]
    public string? DownloadClient { get; set; }

    [JsonPropertyName("indexer")]
    public string? Indexer { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("trackedDownloadStatus")]
    public string? TrackedDownloadStatus { get; set; }

    [JsonPropertyName("trackedDownloadState")]
    public string? TrackedDownloadState { get; set; }

    [JsonPropertyName("statusMessages")]
    public List<ArrQueueStatusMessage> StatusMessages { get; set; } = [];

    public bool HasStatusMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var trimmed = message.Trim();
        // Single-word rules such as "Sample" must match the whole message so they
        // do not collide with longer rules like "Unable to determine if file is a sample".
        var exactOnly = !trimmed.Any(char.IsWhiteSpace);
        return StatusMessages
            .SelectMany(x => x.Messages)
            .Any(x => exactOnly
                ? string.Equals(x.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)
                : x.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
