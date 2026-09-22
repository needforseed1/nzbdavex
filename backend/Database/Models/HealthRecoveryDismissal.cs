using Microsoft.EntityFrameworkCore;

namespace NzbWebDAV.Database.Models;

/// <summary>Remembers dismissed recovery scopes without keeping them active in the issues UI.</summary>
public sealed class HealthRecoveryDismissal
{
    public Guid DavItemId { get; set; }
    public Guid? SourceNzbId { get; set; }
    public string Scope { get; set; } = "Episode";
    public long DismissedAt { get; set; }

    internal static void Configure(ModelBuilder b) => b.Entity<HealthRecoveryDismissal>(e =>
    {
        e.ToTable("HealthRecoveryDismissals");
        e.HasKey(x => x.DavItemId);
        e.Property(x => x.DavItemId).ValueGeneratedNever();
        e.HasIndex(x => x.SourceNzbId).HasFilter("\"SourceNzbId\" IS NOT NULL");
    });
}
