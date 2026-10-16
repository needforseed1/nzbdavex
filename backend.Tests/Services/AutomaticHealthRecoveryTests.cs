using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.SabControllers;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;
using static NzbWebDAV.Database.Models.HealthCheckResult;

namespace NzbWebDAV.Tests.Services;

public class AutomaticHealthRecoveryTests
{
    [Fact]
    public async Task DisabledByDefaultAndIndependentOfAutomaticHealthChecks()
    {
        await using var f = await Fixture.Create();
        await f.AddFile(HealthResult.Unhealthy);
        Assert.False(f.Config.IsAutomaticHealthRecoveryEnabled());
        Assert.Equal(0, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        f.Set("repair.enable", "false");
        f.Set("repair.auto-recovery-enabled", "true");
        Assert.Equal(1, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        Assert.True((await f.Db.HealthRecoveries.SingleAsync()).Automatic);
    }

    [Fact]
    public async Task OnlyCurrentConfirmedFailuresAreEnrolled()
    {
        await using var f = await Fixture.Create(enabled: true);
        var failure = await f.AddFile(HealthResult.Unhealthy);
        await f.AddFile(HealthResult.Healthy);
        await f.AddFile(HealthResult.Unverified);
        await f.AddFile(null);
        var old = await f.AddFile(HealthResult.Unhealthy);
        f.Db.HealthCheckResults.Add(new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = old.DavItemId,
            Path = old.Path, Result = HealthResult.Healthy, CreatedAt = old.CreatedAt.AddDays(1) });
        var historical = await f.AddFile(HealthResult.Unhealthy);
        (await f.Db.Items.SingleAsync(x => x.Id == historical.DavItemId)).HistoryItemId = Guid.NewGuid();
        await f.Db.SaveChangesAsync();
        Assert.Equal(1, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        Assert.Equal(failure.Id, (await f.Db.HealthRecoveries.SingleAsync()).ResultId);
    }

    [Fact]
    public async Task OlderStreamedFailuresDoNotStarveArrRepairs()
    {
        // Streamed files are health-checked, but no Arr knows them. Enrollment reads the
        // 100 oldest failures, so damaged streams must not fill that batch.
        await using var f = await Fixture.Create(enabled: true);
        var streamingJob = new HistoryItem { Id = Guid.NewGuid(), FileName = "show.nzb", JobName = "show",
            Category = "TV", SubmissionSource = SabRequestSource.StreamingSubmissionSource };
        f.Db.HistoryItems.Add(streamingJob);
        for (var i = 0; i < 100; i++)
        {
            var streamed = await f.AddFile(HealthResult.Unhealthy);
            (await f.Db.Items.SingleAsync(x => x.Id == streamed.DavItemId)).HistoryItemId = streamingJob.Id;
        }
        var arrFailure = await f.AddFile(HealthResult.Unhealthy, newer: true);
        await f.Db.SaveChangesAsync();

        Assert.Equal(1, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        Assert.Equal(arrFailure.Id, (await f.Db.HealthRecoveries.SingleAsync()).ResultId);
    }

    [Theory]
    [InlineData("episode", 2, "Episode")]
    [InlineData("season-pack", 1, "Resolving")]
    public async Task PolicyQueuesDistinctEpisodesOrOneWholeSeason(string scope, int count, string expectedScope)
    {
        await using var f = await Fixture.Create(enabled: true);
        f.Set("repair.recovery-scope", scope);
        await f.AddFile(HealthResult.Unhealthy);
        await f.AddFile(HealthResult.Unhealthy);
        Assert.Equal(count, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        Assert.Equal(count, await f.Db.HealthRecoveries.CountAsync());
        Assert.All(await f.Db.HealthRecoveries.ToListAsync(), x => Assert.Equal(expectedScope, x.Scope));
        Assert.Equal(0, await f.Service.EnqueueAutomaticAsync(f.Db, default));
    }

    [Theory]
    [InlineData("Show.S22E12.nzb")]
    [InlineData("Movie.2025.nzb")]
    public async Task FullSeasonPolicyStillQueuesStandaloneMedia(string name)
    {
        await using var f = await Fixture.Create(enabled: true, name: name);
        f.Set("repair.recovery-scope", "season-pack");
        await f.AddFile(HealthResult.Unhealthy);
        Assert.Equal(1, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        Assert.Equal("Episode", (await f.Db.HealthRecoveries.SingleAsync()).Scope);
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("NoMatch")]
    [InlineData("Attention")]
    [InlineData("Monitoring")]
    [InlineData("Replaced")]
    public async Task ExistingAttemptIsNeverAutomaticallyRetriedEvenAfterNewFailure(string state)
    {
        await using var f = await Fixture.Create(enabled: true);
        var result = await f.AddFile(HealthResult.Unhealthy);
        var job = new HealthRecovery { DavItemId = result.DavItemId, ResultId = result.Id, SourceNzbId = f.Source,
            Scope = "Episode", State = state, RunId = Guid.NewGuid(), Automatic = false };
        var runId = job.RunId;
        f.Db.HealthRecoveries.Add(job);
        f.Db.HealthCheckResults.Add(new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = result.DavItemId,
            Path = result.Path, Result = HealthResult.Unhealthy, CreatedAt = result.CreatedAt.AddDays(1) });
        await f.Db.SaveChangesAsync();
        Assert.Equal(0, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        Assert.Equal(runId, job.RunId);
        Assert.Equal(state, job.State);
        Assert.False(job.Automatic);
    }

    [Fact]
    public async Task RepairStoppedByAMissingLibraryLinkIsRetriedLaterButNoOtherFailureIs()
    {
        await using var f = await Fixture.Create(enabled: true);
        async Task<HealthRecovery> Failed(string message, TimeSpan age, string? target = null)
        {
            var result = await f.AddFile(HealthResult.Unhealthy);
            var job = new HealthRecovery { DavItemId = result.DavItemId, ResultId = result.Id, SourceNzbId = f.Source,
                Scope = "Episode", State = "Failed", RunId = Guid.NewGuid(), Automatic = true, Message = message,
                TargetJson = target, RequestedAt = (DateTimeOffset.UtcNow - age).ToUnixTimeMilliseconds() };
            f.Db.HealthRecoveries.Add(job);
            return job;
        }
        var old = TimeSpan.FromHours(7);
        var noLink = await Failed(HealthRecoveryService.NoLibraryLinkMessage + " No library files were removed.", old);
        var doubted = await Failed(HealthRecoveryService.LibraryScanDoubtMessage + ": library folder /library/tv has no links.", old);
        var recent = await Failed(HealthRecoveryService.NoLibraryLinkMessage, TimeSpan.FromHours(1));
        var other = await Failed("Arr could not grab the selected release.", old);
        var deleted = await Failed(HealthRecoveryService.NoLibraryLinkMessage, old, "{}");
        await f.Db.SaveChangesAsync();

        Assert.Equal(2, await f.Service.EnqueueAutomaticAsync(f.Db, default));

        var states = await f.Db.HealthRecoveries.AsNoTracking().ToDictionaryAsync(x => x.DavItemId, x => x.State);
        Assert.Equal("Queued", states[noLink.DavItemId]);
        Assert.Equal("Queued", states[doubted.DavItemId]);
        Assert.Equal("Failed", states[recent.DavItemId]);
        Assert.Equal("Failed", states[other.DavItemId]);
        Assert.Equal("Failed", states[deleted.DavItemId]);
    }

    [Fact]
    public async Task DisablingStopsNewEnrollmentAndManualChoicesIgnoreAutomaticPolicy()
    {
        await using var f = await Fixture.Create(enabled: true);
        await f.AddFile(HealthResult.Unhealthy);
        Assert.Equal(1, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        f.Set("repair.auto-recovery-enabled", "false");
        f.Set("repair.recovery-scope", "season-pack");
        var next = await f.AddFile(HealthResult.Unhealthy);
        Assert.Equal(0, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        var manual = Assert.Single(await f.Service.EnqueueBatchAsync(f.Db, next.Id, null, null, null, default));
        Assert.False(manual.Automatic);
        Assert.Equal("Episode", manual.Scope);
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("NoMatch")]
    [InlineData("Attention")]
    [InlineData("Partial")]
    public async Task DismissalSurvivesRestartAndNewFailureButAllowsExplicitManualRepair(string state)
    {
        await using var f = await Fixture.Create(enabled: true);
        var result = await f.AddFile(HealthResult.Unhealthy);
        Assert.Equal(1, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        var job = await f.Db.HealthRecoveries.SingleAsync();
        var oldRunId = job.RunId;
        job.State = state;
        await f.Db.SaveChangesAsync();

        Assert.True(await f.Service.DismissAsync(f.Db, result.Id, job.RunId, default));
        Assert.Empty(await f.Db.HealthRecoveries.ToListAsync());
        await f.Restart();
        Assert.Equal(0, await f.Service.EnqueueAutomaticAsync(f.Db, default));

        var newer = new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = result.DavItemId,
            Path = result.Path, Result = HealthResult.Unhealthy, CreatedAt = result.CreatedAt.AddDays(1) };
        f.Db.HealthCheckResults.Add(newer);
        await f.Db.SaveChangesAsync();
        Assert.Equal(0, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        Assert.True(Assert.Single((await f.Service.PreviewAsync(f.Db, newer.Id, default)).Files).CanRepair);

        var manual = Assert.Single(await f.Service.EnqueueBatchAsync(f.Db, newer.Id, null, null, null, default));
        Assert.False(manual.Automatic);
        Assert.Equal("Queued", manual.State);
        Assert.NotEqual(oldRunId, manual.RunId);
        Assert.Single(await f.Db.HealthRecoveryDismissals.ToListAsync());
    }

    [Theory]
    [InlineData("Show.S22.nzb", "episode")]
    [InlineData("Show.S22E12.nzb", "season-pack")]
    public async Task DismissingAnEpisodeLeavesAutomaticSiblingRepairsAvailable(string name, string policy)
    {
        await using var f = await Fixture.Create(enabled: true, name: name);
        var first = await f.AddFile(HealthResult.Unhealthy);
        var second = await f.AddFile(HealthResult.Unhealthy);
        var job = Assert.Single(await f.Service.EnqueueBatchAsync(f.Db, first.Id, null, null, null, default));
        job.State = "Failed";
        await f.Db.SaveChangesAsync();
        await f.Service.DismissAsync(f.Db, first.Id, job.RunId, default);
        f.Set("repair.recovery-scope", policy);

        Assert.Equal(1, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        Assert.Equal(second.Id, (await f.Db.HealthRecoveries.SingleAsync()).ResultId);
    }

    [Theory]
    [InlineData("episode")]
    [InlineData("season-pack")]
    public async Task DismissingASeasonSuppressesItsSiblingsAcrossAutomaticPolicies(string policy)
    {
        await using var f = await Fixture.Create(enabled: true);
        var first = await f.AddFile(HealthResult.Unhealthy);
        await f.AddFile(HealthResult.Unhealthy);
        var job = Assert.Single(await f.Service.EnqueueBatchAsync(f.Db, first.Id, null, "season-pack", null, default));
        job.Scope = "SeasonPack";
        job.State = "NoMatch";
        await f.Db.SaveChangesAsync();
        await f.Service.DismissAsync(f.Db, first.Id, job.RunId, default);
        f.Set("repair.recovery-scope", policy);

        Assert.Equal(0, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        // Starting and dismissing an explicitly selected episode preserves the earlier season exclusion.
        var manual = Assert.Single(await f.Service.EnqueueBatchAsync(f.Db, first.Id, null, "episode", null, default));
        manual.State = "Failed";
        await f.Db.SaveChangesAsync();
        await f.Service.DismissAsync(f.Db, first.Id, manual.RunId, default);
        Assert.Equal("SeasonPack", (await f.Db.HealthRecoveryDismissals.SingleAsync()).Scope);
        Assert.Equal(0, await f.Service.EnqueueAutomaticAsync(f.Db, default));
    }

    [Fact]
    public async Task FullSeasonPolicyCannotBypassAnEpisodeDismissalOrStarveOtherSources()
    {
        await using var f = await Fixture.Create(enabled: true);
        var dismissed = await f.AddFile(HealthResult.Unhealthy);
        var job = Assert.Single(await f.Service.EnqueueBatchAsync(f.Db, dismissed.Id, null, "episode", null, default));
        job.State = "Failed";
        await f.Db.SaveChangesAsync();
        await f.Service.DismissAsync(f.Db, dismissed.Id, job.RunId, default);
        for (var i = 0; i < 100; i++) await f.AddFile(HealthResult.Unhealthy);
        var fresh = await f.AddFile(HealthResult.Unhealthy, newer: true);
        var freshSource = Guid.NewGuid();
        f.Db.NzbNames.Add(new NzbName { Id = freshSource, FileName = "Other.Show.S01.nzb" });
        (await f.Db.Items.SingleAsync(x => x.Id == fresh.DavItemId)).NzbBlobId = freshSource;
        await f.Db.SaveChangesAsync();
        f.Set("repair.recovery-scope", "season-pack");

        Assert.Equal(1, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        Assert.Equal(fresh.Id, (await f.Db.HealthRecoveries.SingleAsync()).ResultId);
    }

    [Fact]
    public async Task BlockedSeasonsCannotStarveNewerAutomaticRepairs()
    {
        await using var f = await Fixture.Create(enabled: true);
        f.Set("repair.recovery-scope", "season-pack");
        var blocked = await f.AddFile(HealthResult.Unhealthy);
        f.Db.HealthRecoveries.Add(new HealthRecovery { DavItemId = blocked.DavItemId, ResultId = blocked.Id,
            SourceNzbId = f.Source, Scope = "Episode", State = "NoMatch" });
        for (var i = 0; i < 100; i++) await f.AddFile(HealthResult.Unhealthy);
        var fresh = await f.AddFile(HealthResult.Unhealthy, newer: true);
        var freshSource = Guid.NewGuid();
        f.Db.NzbNames.Add(new NzbName { Id = freshSource, FileName = "Other.Show.S01.nzb" });
        (await f.Db.Items.SingleAsync(x => x.Id == fresh.DavItemId)).NzbBlobId = freshSource;
        await f.Db.SaveChangesAsync();
        Assert.Equal(1, await f.Service.EnqueueAutomaticAsync(f.Db, default));
        Assert.Equal(fresh.Id, (await f.Db.HealthRecoveries.SingleAsync(x => x.Automatic)).ResultId);
    }

    [Fact]
    public async Task MigrationPreservesExistingRepairsAsManual()
    {
        await using var f = await Fixture.Create();
        await f.Db.Database.ExecuteSqlRawAsync("ALTER TABLE HealthRecoveries DROP COLUMN Automatic");
        await f.Db.Database.ExecuteSqlRawAsync("""
            INSERT INTO HealthRecoveries (DavItemId, ResultId, RunId, Scope, State, Message, Revision,
                RequestedAt, SubmittedAt, IndexerId, HistoryBaseline, ExcludedTitlesJson)
            VALUES ('11111111-1111-1111-1111-111111111111', '22222222-2222-2222-2222-222222222222',
                '33333333-3333-3333-3333-333333333333', 'Episode', 'Queued', 'Waiting', 0, 0, 0, 0, 0, '[]')
            """);
        foreach (var operation in new NzbWebDAV.Database.Migrations.AddAutomaticHealthRecovery().UpOperations
            .Cast<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
            await f.Db.Database.ExecuteSqlRawAsync(operation.Sql);
        Assert.False((await f.Db.HealthRecoveries.SingleAsync()).Automatic);
    }

    private sealed class Fixture(SqliteConnection connection, DavDatabaseContext db, ConfigManager config) : IAsyncDisposable
    {
        public DavDatabaseContext Db => db;
        public ConfigManager Config => config;
        public Guid Source { get; } = Guid.NewGuid();
        public HealthRecoveryService Service { get; private set; } = new(config);
        public void Set(string name, string value) => config.UpdateValues([new() { ConfigName = name, ConfigValue = value }]);
        public static async Task<Fixture> Create(bool enabled = false, string name = "Show.S22.nzb")
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var fixture = new Fixture(connection, db, new ConfigManager());
            fixture.Set("media.library-dir", "/library");
            fixture.Set("arr.instances", "{\"SonarrInstances\":[{\"Host\":\"http://arr.test\",\"ApiKey\":\"test\"}]}");
            if (enabled) fixture.Set("repair.auto-recovery-enabled", "true");
            db.NzbNames.Add(new NzbName { Id = fixture.Source, FileName = name });
            await db.SaveChangesAsync();
            return fixture;
        }
        public async Task<HealthCheckResult> AddFile(HealthResult? verdict, bool newer = false)
        {
            var file = new DavItem { Id = Guid.NewGuid(), IdPrefix = "test", Name = "episode.mkv", Path = "/content/episode.mkv",
                Type = DavItem.ItemType.UsenetFile, NzbBlobId = Source };
            var result = new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = file.Id, Path = file.Path,
                Result = verdict ?? HealthResult.Unverified, CreatedAt = DateTimeOffset.FromUnixTimeSeconds(newer ? 99999 : 12345) };
            db.Items.Add(file);
            if (verdict is not null) db.HealthCheckResults.Add(result);
            await db.SaveChangesAsync();
            return result;
        }
        public async Task Restart()
        {
            Service.Dispose();
            await db.DisposeAsync();
            db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options);
            Service = new HealthRecoveryService(config);
        }
        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
