using Microsoft.EntityFrameworkCore;

namespace NzbWebDAV.Database.Models;

/// <summary>Article-verification receipts survive SAB history removal and Arr-owned retries.</summary>
public sealed class HealthRecoveryDownloadVerification
{
    public string DownloadId { get; set; } = null!;
    public long VerifiedAt { get; set; }

    internal static void Configure(ModelBuilder b) => b.Entity<HealthRecoveryDownloadVerification>(e =>
    {
        e.ToTable("HealthRecoveryDownloadVerifications");
        e.HasKey(x => x.DownloadId);
        e.Property(x => x.DownloadId).ValueGeneratedNever();
    });
}
