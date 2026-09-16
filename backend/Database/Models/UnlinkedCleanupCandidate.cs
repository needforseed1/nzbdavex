using Microsoft.EntityFrameworkCore;

namespace NzbWebDAV.Database.Models;

public sealed class UnlinkedCleanupCandidate
{
    public Guid RunId { get; set; }
    public Guid DavItemId { get; set; }
    public string Path { get; set; } = null!;
    public int CapturedType { get; set; }
    public int CapturedSubType { get; set; }
    public DateTime CapturedCreatedAt { get; set; }
    public UnlinkedCleanupCandidateOutcome Outcome { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }

    internal static void Configure(ModelBuilder b) => b.Entity<UnlinkedCleanupCandidate>(e =>
    {
        e.ToTable("UnlinkedCleanupCandidates");
        e.HasKey(x => new { x.RunId, x.DavItemId });
        e.Property(x => x.Path).IsRequired();
        e.Property(x => x.Outcome).HasConversion<string>().IsRequired();
        e.Property(x => x.Reason).IsRequired(false);
        e.Property(x => x.ProcessedAt).HasConversion(
            x => x.HasValue ? x.Value.ToUnixTimeSeconds() : (long?)null,
            x => x.HasValue ? DateTimeOffset.FromUnixTimeSeconds(x.Value) : null);
        e.HasOne<UnlinkedCleanupRun>()
            .WithMany()
            .HasForeignKey(x => x.RunId)
            .OnDelete(DeleteBehavior.Cascade);
        e.HasIndex(x => new { x.RunId, x.Outcome });
    });
}

public enum UnlinkedCleanupCandidateOutcome
{
    Pending,
    Deleted,
    Skipped,
}
