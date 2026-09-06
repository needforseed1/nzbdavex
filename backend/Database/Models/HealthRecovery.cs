using Microsoft.EntityFrameworkCore;

namespace NzbWebDAV.Database.Models;

/// <summary>Manual replacement state, separate from the immutable article-availability verdict.</summary>
public sealed class HealthRecovery
{
    public Guid DavItemId { get; set; }
    public Guid? SourceNzbId { get; set; }
    public string Scope { get; set; } = "Legacy";
    public Guid ResultId { get; set; }
    public Guid RunId { get; set; }
    public int Revision { get; set; }
    public long RequestedAt { get; set; }
    public long SubmittedAt { get; set; }
    public string State { get; set; } = "Queued";
    public string Message { get; set; } = "Waiting to search Arr. Existing file retained.";
    public string? ArrHost { get; set; }
    public string? ArrKind { get; set; }
    public string? TargetJson { get; set; }
    public string? ReleaseTitle { get; set; }
    public string? ReleaseGuid { get; set; }
    public int IndexerId { get; set; }
    public int HistoryBaseline { get; set; }
    public string? DownloadId { get; set; }
    public string? VerifiedDownloadId { get; set; }
    public string ExcludedTitlesJson { get; set; } = "[]";

    public static bool CanRetry(string state) => state is "Failed" or "NoMatch" or "Partial";
    public static bool MustMonitor(string state) => state is "Submitting" or "Monitoring" or "Attention";

    public static void Configure(ModelBuilder b) => b.Entity<HealthRecovery>(e =>
    {
        e.ToTable("HealthRecoveries");
        e.HasKey(x => x.DavItemId);
        e.Property(x => x.DavItemId).ValueGeneratedNever();
        e.Property(x => x.Revision).IsConcurrencyToken();
        e.HasIndex(x => new { x.State, x.RequestedAt });
        e.HasIndex(x => x.SourceNzbId).IsUnique().HasFilter("\"SourceNzbId\" IS NOT NULL");
    });
}
