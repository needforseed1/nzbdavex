using Microsoft.EntityFrameworkCore;

namespace NzbWebDAV.Database.Models;

/// <summary>Latest recheck per file. Completed attempts remain in HealthCheckResults.</summary>
public sealed class HealthCheckJob
{
    public Guid DavItemId { get; set; }
    public Guid RunId { get; set; }
    public int Revision { get; set; }
    public string Path { get; set; } = "";
    public long RequestedAt { get; set; }
    public bool Manual { get; set; }
    public bool OverrideWindow { get; set; }
    public string State { get; set; } = "Pending";
    public int CheckedSegments { get; set; }
    public int TotalSegments { get; set; }
    public string Fingerprint { get; set; } = "";
    public string MissingArticleIdsJson { get; set; } = "[]";
    public HealthCheckResult.HealthResult? Result { get; set; }
    public string? Message { get; set; }

    public static void Configure(ModelBuilder builder) => builder.Entity<HealthCheckJob>(e =>
    {
        e.ToTable("HealthCheckJobs");
        e.HasKey(x => x.DavItemId);
        e.Property(x => x.DavItemId).ValueGeneratedNever();
        e.Property(x => x.Revision).IsConcurrencyToken();
        e.HasIndex(x => new { x.State, x.RequestedAt });
    });
}
