using Microsoft.EntityFrameworkCore;

namespace NzbWebDAV.Database.Models;

public sealed class UnlinkedCleanupRun
{
    public Guid Id { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public UnlinkedCleanupRunStatus Status { get; set; }
    public int RawLinkCount { get; set; }
    public int UniqueLinkedFileCount { get; set; }
    public int CandidateCount { get; set; }
    /// <summary>Eligible mounted files when the scan ran; 0 for runs recorded before this was tracked.</summary>
    public int MountedFileCount { get; set; }
    public int DeletedCount { get; set; }
    public int SkippedCount { get; set; }
    public string? Message { get; set; }
    /// <summary>Links per library folder and unrecognized links, as JSON; null for runs recorded before this was tracked.</summary>
    public string? ScanDetailsJson { get; set; }

    internal static void Configure(ModelBuilder b) => b.Entity<UnlinkedCleanupRun>(e =>
    {
        e.ToTable("UnlinkedCleanupRuns");
        e.HasKey(x => x.Id);
        e.Property(x => x.Id).ValueGeneratedNever();
        e.Property(x => x.CreatedAt).HasConversion(x => x.ToUnixTimeSeconds(), x => DateTimeOffset.FromUnixTimeSeconds(x));
        e.Property(x => x.ConsumedAt).HasConversion(
            x => x.HasValue ? x.Value.ToUnixTimeSeconds() : (long?)null,
            x => x.HasValue ? DateTimeOffset.FromUnixTimeSeconds(x.Value) : null);
        e.Property(x => x.CompletedAt).HasConversion(
            x => x.HasValue ? x.Value.ToUnixTimeSeconds() : (long?)null,
            x => x.HasValue ? DateTimeOffset.FromUnixTimeSeconds(x.Value) : null);
        e.Property(x => x.Status).HasConversion<string>().IsRequired();
        e.Property(x => x.Message).IsRequired(false);
        e.Property(x => x.ScanDetailsJson).IsRequired(false);
        e.HasIndex(x => x.CreatedAt);
    });
}

public enum UnlinkedCleanupRunStatus
{
    Ready,
    Processing,
    Consumed,
    Aborted,
    Failed,
}
