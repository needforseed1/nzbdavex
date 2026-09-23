using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using NzbWebDAV.Database.Interceptors;
using NzbWebDAV.Database.MigrationHelpers;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Database;

/// <summary>
/// Dedicated metrics store. Lives in its own SQLite file so it can be vacuumed,
/// backed up, or wiped without touching the operational database. All timestamps
/// are stored as unix milliseconds (INTEGER) so charts can bucket by minute/hour
/// without per-row conversion overhead.
/// </summary>
public sealed class MetricsDbContext : DbContext
{
    public MetricsDbContext() : base(Options.Value) { }

    internal MetricsDbContext(DbContextOptions<MetricsDbContext> options) : base(options) { }

    public static string DatabaseFilePath => Path.Join(DavDatabaseContext.ConfigPath, "metrics.sqlite");

    private static readonly Lazy<DbContextOptions<MetricsDbContext>> Options = new(() =>
        new DbContextOptionsBuilder<MetricsDbContext>()
            .UseSqlite($"Data Source={DatabaseFilePath}")
            .AddInterceptors(new SqliteMetricsPragmas())
            .ReplaceService<IMigrationsSqlGenerator, SqliteMigrationsSqlGenerator<SqliteMigrationsSqlGenerator>>()
            .Options
    );

    public DbSet<SegmentFetch> SegmentFetches => Set<SegmentFetch>();
    public DbSet<ReadSession> ReadSessions => Set<ReadSession>();
    public DbSet<MetricEvent> MetricEvents => Set<MetricEvent>();
    public DbSet<ThroughputMinute> ThroughputMinutes => Set<ThroughputMinute>();
    public DbSet<ProviderMinute> ProviderMinutes => Set<ProviderMinute>();
    public DbSet<ProviderHourly> ProviderHourly => Set<ProviderHourly>();
    public DbSet<FailoverMiss> FailoverMisses => Set<FailoverMiss>();
    public DbSet<FailoverHourly> FailoverHourly => Set<FailoverHourly>();
    public DbSet<CatalogueDaily> CatalogueDaily => Set<CatalogueDaily>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<SegmentFetch>(e =>
        {
            e.ToTable("SegmentFetches");
            e.HasKey(x => x.Id);

            e.Property(x => x.At).IsRequired();
            e.Property(x => x.Provider).IsRequired().HasMaxLength(255);
            e.Property(x => x.Status).HasConversion<int>().IsRequired();
            e.Property(x => x.Bytes).IsRequired();
            e.Property(x => x.DurationMs).IsRequired();
            e.Property(x => x.Retries).IsRequired();

            e.HasIndex(x => x.At);
            e.HasIndex(x => new { x.Provider, x.At });
        });

        b.Entity<ReadSession>(e =>
        {
            e.ToTable("ReadSessions");
            e.HasKey(x => x.Id);

            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.StartedAt).IsRequired();
            e.Property(x => x.EndedAt).IsRequired();
            e.Property(x => x.DurationMs).IsRequired();
            e.Property(x => x.Path).IsRequired();
            e.Property(x => x.BytesServed).IsRequired();
            e.Property(x => x.BytesFetched).IsRequired();
            e.Property(x => x.FailoverSaves).IsRequired();
            e.Property(x => x.EndReason).HasConversion<int>().IsRequired();
            e.Property(x => x.RequestCount).IsRequired();
            e.Property(x => x.MaxOffset).IsRequired();
            e.Property(x => x.UpstreamStalls).IsRequired();
            e.Property(x => x.MaxUpstreamStallMs).IsRequired();
            e.Property(x => x.TotalUpstreamStallMs).IsRequired();
            e.Property(x => x.UpstreamWaitWallMs).IsRequired();
            e.Property(x => x.MaxUpstreamWaitWallMs).IsRequired();
            e.Property(x => x.HeadOfLineStalls).IsRequired();
            e.Property(x => x.TotalHeadOfLineStallMs).IsRequired();
            e.Property(x => x.DownstreamStalls).IsRequired();
            e.Property(x => x.MaxDownstreamStallMs).IsRequired();
            e.Property(x => x.TotalDownstreamStallMs).IsRequired();
            e.Property(x => x.FallbackRescues).IsRequired();
            e.Property(x => x.ProviderRotations).IsRequired();
            e.Property(x => x.FallbackBudgetExhaustions).IsRequired();
            e.Property(x => x.CacheHits).IsRequired();
            e.Property(x => x.CacheMisses).IsRequired();
            e.Property(x => x.ConnectionPermitWaits).IsRequired();
            e.Property(x => x.MaxConnectionPermitWaitMs).IsRequired();
            e.Property(x => x.ProviderPoolWaits).IsRequired();
            e.Property(x => x.MaxProviderPoolWaitMs).IsRequired();
            e.Property(x => x.ZeroFilledSegments).IsRequired();
            e.Property(x => x.ZeroFilledBytes).IsRequired();
            e.Property(x => x.BodyStallRecoveries).IsRequired();
            e.Property(x => x.PlexPurpose).HasMaxLength(64);
            e.Property(x => x.PlexConfidence).HasMaxLength(32);
            e.Property(x => x.PlexProduct).HasMaxLength(255);
            e.Property(x => x.PlexPlayer).HasMaxLength(255);
            e.Property(x => x.PlexPlatform).HasMaxLength(255);
            e.Property(x => x.PlexRatingKey).HasMaxLength(255);
            e.Property(x => x.PlexDetail).HasMaxLength(512);
            e.Property(x => x.PlexPlaybackImpact).HasMaxLength(32);

            e.HasIndex(x => x.StartedAt);
            e.HasIndex(x => x.Path);
            e.HasIndex(x => new { x.DavItemId, x.StartedAt });
        });

        b.Entity<MetricEvent>(e =>
        {
            e.ToTable("MetricEvents");
            e.HasKey(x => x.Id);

            e.Property(x => x.At).IsRequired();
            e.Property(x => x.Kind).IsRequired().HasMaxLength(64);

            e.HasIndex(x => new { x.Kind, x.At });
        });

        b.Entity<ThroughputMinute>(e =>
        {
            e.ToTable("ThroughputMinutes");
            e.HasKey(x => x.Minute);

            e.Property(x => x.Minute).ValueGeneratedNever();
            e.Property(x => x.BytesServed).IsRequired();
            e.Property(x => x.BytesFetched).IsRequired();
            e.Property(x => x.Articles).IsRequired();
            e.Property(x => x.Errors).IsRequired();
            e.Property(x => x.ActiveReadsMax).IsRequired();
        });

        b.Entity<ProviderMinute>(e =>
        {
            e.ToTable("ProviderMinutes");
            e.HasKey(x => new { x.Minute, x.Provider });

            e.Property(x => x.Provider).IsRequired().HasMaxLength(255);
            e.Property(x => x.Articles).IsRequired();
            e.Property(x => x.BytesFetched).IsRequired();
            e.Property(x => x.Errors).IsRequired();
            e.Property(x => x.Missing).IsRequired();
            e.Property(x => x.Retries).IsRequired();
            e.Property(x => x.FailoverSaves).IsRequired();
            e.Property(x => x.SumDurationMs).IsRequired();
        });

        b.Entity<ProviderHourly>(e =>
        {
            e.ToTable("ProviderHourly");
            e.HasKey(x => new { x.Hour, x.Provider });

            e.Property(x => x.Provider).IsRequired().HasMaxLength(255);
            e.Property(x => x.Articles).IsRequired();
            e.Property(x => x.BytesFetched).IsRequired();
            e.Property(x => x.Errors).IsRequired();
            e.Property(x => x.Missing).IsRequired();
            e.Property(x => x.Retries).IsRequired();
            e.Property(x => x.FailoverSaves).IsRequired();
            e.Property(x => x.SumDurationMs).IsRequired();
        });

        b.Entity<FailoverMiss>(e =>
        {
            e.ToTable("FailoverMisses");
            e.HasKey(x => x.Id);

            e.Property(x => x.At).IsRequired();
            e.Property(x => x.FromProvider).IsRequired().HasMaxLength(255);
            e.Property(x => x.ToProvider).IsRequired().HasMaxLength(255);
            e.Property(x => x.Reason).HasConversion<int>().IsRequired();

            e.HasIndex(x => x.At);
        });

        b.Entity<FailoverHourly>(e =>
        {
            e.ToTable("FailoverHourly");
            e.HasKey(x => new { x.Hour, x.FromProvider, x.ToProvider, x.Reason });

            e.Property(x => x.FromProvider).IsRequired().HasMaxLength(255);
            e.Property(x => x.ToProvider).IsRequired().HasMaxLength(255);
            e.Property(x => x.Reason).HasConversion<int>().IsRequired();
            e.Property(x => x.Count).IsRequired();
        });

        b.Entity<CatalogueDaily>(e =>
        {
            e.ToTable("CatalogueDaily");
            e.HasKey(x => x.Day);

            e.Property(x => x.Day).ValueGeneratedNever();
            e.Property(x => x.FileCount).IsRequired();
            e.Property(x => x.TotalBytes).IsRequired();
            e.Property(x => x.AddedCount).IsRequired();
            e.Property(x => x.RemovedCount).IsRequired();
        });
    }
}
