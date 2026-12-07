using System.Text.Json;
using NzbWebDAV.Config;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Models;

namespace NzbWebDAV.Tests.Config;

public class ConfigManagerTests
{
    [Fact]
    public void NzbBackupRetentionDefaultsToFiftyAndClampsToAtLeastOne()
    {
        Assert.Equal(50, new ConfigManager().GetNzbBackupRetentionCount());
        Assert.Equal(1, WithValues(
            ("api.nzb-backup-retention-count", "0")).GetNzbBackupRetentionCount());
        Assert.Equal(75, WithValues(
            ("api.nzb-backup-retention-count", "75")).GetNzbBackupRetentionCount());
    }

    [Fact]
    public void InvalidScalarValuesFallBackWithoutThrowing()
    {
        var config = WithValues(
            ("api.ensure-importable-video", "not-a-boolean"),
            ("usenet.max-download-connections", "not-an-integer"),
            ("usenet.read-ahead-mb", "not-an-integer"),
            ("usenet.segment-cache.max-gb", "not-a-long"),
            ("usenet.streaming-priority", "not-an-integer"));

        Assert.True(config.IsEnsureImportableVideoEnabled());
        Assert.Equal(1, config.GetMaxDownloadConnections());
        Assert.Equal(32L * 1024 * 1024, config.GetReadAheadBytes());
        Assert.Equal(10L * 1024 * 1024 * 1024, config.GetSegmentCacheMaxBytes());
        Assert.Equal(80, config.GetStreamingPriority().HighPriorityOdds);
    }

    [Fact]
    public void ScalarValuesAreClampedToSafeRanges()
    {
        var config = WithValues(
            ("usenet.max-download-connections", "-5"),
            ("usenet.read-ahead-mb", "0"),
            ("usenet.segment-cache.max-gb", long.MaxValue.ToString()),
            ("usenet.pipelining.depth", "96"),
            ("usenet.pipelining.health.depth", "129"),
            ("usenet.streaming-priority", "500"));

        Assert.Equal(1, config.GetMaxDownloadConnections());
        Assert.Equal(1L * 1024 * 1024, config.GetReadAheadBytes());
        Assert.True(config.GetSegmentCacheMaxBytes() > 0);
        Assert.Equal(64, config.GetPipeliningDepth());
        Assert.Equal(64, config.GetHealthPipeliningDepth());
        Assert.Equal(100, config.GetStreamingPriority().HighPriorityOdds);
    }

    [Fact]
    public void ReadAheadUsesLegacyArticleValueUntilNewSettingIsSaved()
    {
        const long bytesPerMiB = 1024L * 1024L;

        Assert.Equal(40 * bytesPerMiB, WithValues(
            ("usenet.article-buffer-size", "40")).GetReadAheadBytes());
        Assert.Equal(96 * bytesPerMiB, WithValues(
            ("usenet.article-buffer-size", "40"),
            ("usenet.read-ahead-mb", "96")).GetReadAheadBytes());
    }

    [Fact]
    public void HealthProviderQualificationIsEnabledEvenWithRetiredOffValue()
    {
        Assert.True(new ConfigManager().IsHealthProviderQualificationEnabled());
        Assert.True(WithValues(
            ("usenet.pipelining.health.provider-qualification.enabled", "false"))
            .IsHealthProviderQualificationEnabled());
    }

    [Fact]
    public void WarmValidationBudgetUsesProviderCapacityAndIgnoresRetiredOverrides()
    {
        Assert.Equal(360, ConfigManager.CalculateAvailableHealthWarmConnections(
            ProviderConfig(providerCount: 4, connectionsPerProvider: 100)));
        Assert.Equal(360, ConfigManager.CalculateAutomaticWarmValidationConnectionBudget(
            ProviderConfig(providerCount: 4, connectionsPerProvider: 100)));
        Assert.Equal(1080, ConfigManager.CalculateAvailableHealthWarmConnections(
            ProviderConfig(providerCount: 12, connectionsPerProvider: 100)));
        Assert.Equal(1080, ConfigManager.CalculateAutomaticWarmValidationConnectionBudget(
            ProviderConfig(providerCount: 12, connectionsPerProvider: 100)));

        var providers = JsonSerializer.Serialize(ProviderConfig(providerCount: 4, connectionsPerProvider: 100));
        var overridden = WithValues(
            ("usenet.providers", providers),
            ("usenet.warm-validation-concurrency", "1024"),
            ("usenet.max-queue-connections", "7"));
        Assert.Equal(360, overridden.GetWarmValidationConnectionBudget());
        Assert.Equal(400, overridden.GetMaxQueueConnections());
    }

    [Fact]
    public void QueueArticleChecksUseAllEligibleProviderConnections()
    {
        var providers = JsonSerializer.Serialize(ProviderConfig(providerCount: 4, connectionsPerProvider: 100));
        var config = WithValues(
            ("usenet.providers", providers),
            ("usenet.pipelining.health.lanes", "16"));

        Assert.Equal(400, config.GetHealthPipeliningLanes());
    }

    [Fact]
    public void ReadyConnectionFloorsUseSafeDefaultsAndClampOverrides()
    {
        var defaults = new ConfigManager();
        Assert.True(defaults.IsReadyConnectionPrewarmingEnabled());
        Assert.Equal(5, defaults.GetPrimaryReadyConnections());
        Assert.Equal(10, defaults.GetHealthReadyConnections());

        var overridden = WithValues(
            ("usenet.ready-connections.primary", "-1"),
            ("usenet.ready-connections.health", "999"));
        Assert.Equal(0, overridden.GetPrimaryReadyConnections());
        Assert.Equal(999, overridden.GetHealthReadyConnections());
    }

    [Fact]
    public void DisablingReadyConnectionPrewarmingUsesZeroEffectiveFloors()
    {
        var disabled = WithValues(
            ("usenet.ready-connections.enabled", "false"),
            ("usenet.ready-connections.primary", "7"),
            ("usenet.ready-connections.health", "12"));

        Assert.False(disabled.IsReadyConnectionPrewarmingEnabled());
        Assert.Equal(0, disabled.GetPrimaryReadyConnections());
        Assert.Equal(0, disabled.GetHealthReadyConnections());

        var restored = WithValues(
            ("usenet.ready-connections.enabled", "true"),
            ("usenet.ready-connections.primary", "7"),
            ("usenet.ready-connections.health", "12"));
        Assert.Equal(7, restored.GetPrimaryReadyConnections());
        Assert.Equal(12, restored.GetHealthReadyConnections());
    }

    [Fact]
    public void PlaybackReservationDefaultsToTwentyAndClampsToUsableCapacity()
    {
        var largeProviders = JsonSerializer.Serialize(
            ProviderConfig(providerCount: 2, connectionsPerProvider: 20));
        var smallProviders = JsonSerializer.Serialize(
            ProviderConfig(providerCount: 2, connectionsPerProvider: 5));

        Assert.Equal(20, WithValues(
            ("usenet.providers", largeProviders)).GetPlaybackReservedConnections());
        Assert.Equal(8, WithValues(
            ("usenet.providers", smallProviders)).GetPlaybackReservedConnections());
        Assert.Equal(3, WithValues(
            ("usenet.providers", largeProviders),
            ("usenet.playback-reserved-connections", "3"))
            .GetPlaybackReservedConnections());
    }

    [Fact]
    public void InvalidAndNullCollectionJsonFallsBackToEmptyConfigs()
    {
        var invalid = WithValues(
            ("arr.instances", "{"),
            ("usenet.providers", "{"),
            ("indexers.instances", "{"),
            ("profiles.instances", "{"));

        Assert.Empty(invalid.GetArrConfig().RadarrInstances);
        Assert.Empty(invalid.GetUsenetProviderConfig().Providers);
        Assert.Empty(invalid.GetIndexerConfig().Indexers);
        Assert.Empty(invalid.GetProfileConfig().Profiles);

        var nullCollections = WithValues(
            ("arr.instances", "{\"RadarrInstances\":null,\"SonarrInstances\":null,\"QueueRules\":null}"),
            ("usenet.providers", "{\"Providers\":null}"),
            ("indexers.instances", "{\"Indexers\":null}"),
            ("profiles.instances", "{\"Profiles\":null}"));

        Assert.Empty(nullCollections.GetArrConfig().RadarrInstances);
        Assert.Empty(nullCollections.GetUsenetProviderConfig().Providers);
        Assert.Empty(nullCollections.GetIndexerConfig().Indexers);
        Assert.Empty(nullCollections.GetProfileConfig().Profiles);
    }

    [Fact]
    public void EnumLikeSettingsAreTrimmedAndCaseNormalized()
    {
        var config = WithValues(
            ("api.duplicate-nzb-behavior", " MARK-FAILED "),
            ("api.import-strategy", " STRM "),
            ("play.verify-mode", " BODY "),
            ("variants.mode", " COLLECT-ALL "),
            ("preflight.mode", " STANDARD "));

        Assert.Equal("mark-failed", config.GetDuplicateNzbBehavior());
        Assert.Equal("strm", config.GetImportStrategy());
        Assert.Equal("body", config.GetPlayVerifyMode());
        Assert.Equal("collect-all", config.GetVariantsMode());
        Assert.Equal("standard", config.GetPreflightMode());
    }

    [Fact]
    public void BlankPathsUseDefaultsAndFilesystemRootIsPreserved()
    {
        var config = WithValues(
            ("api.completed-downloads-dir", "   "),
            ("usenet.segment-cache.path", "   "),
            ("rclone.mount-dir", "/"));

        Assert.Equal("/data/completed-downloads", config.GetStrmCompletedDownloadDir());
        Assert.Equal("/config/segment-cache", config.GetSegmentCachePath());
        Assert.Equal("/", config.GetRcloneMountDir());
    }

    [Fact]
    public void RcloneEndpointAndUserAreNormalizedConsistently()
    {
        var config = WithValues(
            ("rclone.host", "  http://rclone:5572///  "),
            ("rclone.user", "  operator  "));

        Assert.Equal("http://rclone:5572", config.GetRcloneHost());
        Assert.Equal("operator", config.GetRcloneUser());
    }

    [Fact]
    public void UpdateValuesEmitsOnlySettingsWhoseStoredValueChanged()
    {
        var config = new ConfigManager();
        var events = new List<IReadOnlyDictionary<string, string>>();
        config.OnConfigChanged += (_, args) => events.Add(args.ChangedConfig);

        config.UpdateValues([
            new ConfigItem { ConfigName = "one", ConfigValue = "same" },
            new ConfigItem { ConfigName = "two", ConfigValue = "before" },
        ]);
        config.UpdateValues([
            new ConfigItem { ConfigName = "one", ConfigValue = "same" },
            new ConfigItem { ConfigName = "two", ConfigValue = "after" },
        ]);
        config.UpdateValues([
            new ConfigItem { ConfigName = "one", ConfigValue = "same" },
            new ConfigItem { ConfigName = "two", ConfigValue = "after" },
        ]);

        Assert.Equal(2, events.Count);
        Assert.Equal(2, events[0].Count);
        Assert.Single(events[1]);
        Assert.Equal("after", events[1]["two"]);
    }

    [Fact]
    public void ApplyChangesEmitsOnlyEffectiveRemovals()
    {
        var config = WithValues(("present", "value"));
        var events = new List<IReadOnlyDictionary<string, string>>();
        config.OnConfigChanged += (_, args) => events.Add(args.ChangedConfig);

        config.ApplyChanges(new Dictionary<string, string?>
        {
            ["missing"] = null,
            ["present"] = null,
        });
        config.ApplyChanges(new Dictionary<string, string?> { ["present"] = null });

        Assert.Single(events);
        Assert.Single(events[0]);
        Assert.Equal("", events[0]["present"]);
    }

    [Fact]
    public void ProviderFingerprintIgnoresJsonFormattingAndPropertyOrder()
    {
        const string first =
            """{"Providers":[{"Type":0,"Host":"news.example","Port":563,"UseSsl":true,"User":"user","Pass":"pass","MaxConnections":10}]}""";
        const string equivalent =
            """{ "Providers": [ { "MaxConnections": 10, "Pass": "pass", "User": "user", "UseSsl": true, "Port": 563, "Host": "news.example", "Type": 0 } ] }""";
        const string changed =
            """{"Providers":[{"Type":0,"Host":"news.example","Port":563,"UseSsl":true,"User":"user","Pass":"pass","MaxConnections":11}]}""";

        var firstConfig = WithValues(("usenet.providers", first));
        var equivalentConfig = WithValues(("usenet.providers", equivalent));
        var changedConfig = WithValues(("usenet.providers", changed));

        Assert.Equal(
            UsenetStreamingClient.GetPoolConfigFingerprint(firstConfig),
            UsenetStreamingClient.GetPoolConfigFingerprint(equivalentConfig));
        Assert.NotEqual(
            UsenetStreamingClient.GetPoolConfigFingerprint(firstConfig),
            UsenetStreamingClient.GetPoolConfigFingerprint(changedConfig));

        var changedReadyFloor = WithValues(
            ("usenet.providers", first),
            ("usenet.ready-connections.primary", "6"));
        Assert.NotEqual(
            UsenetStreamingClient.GetPoolConfigFingerprint(firstConfig),
            UsenetStreamingClient.GetPoolConfigFingerprint(changedReadyFloor));

        var disabledReadyFloors = WithValues(
            ("usenet.providers", first),
            ("usenet.ready-connections.enabled", "false"));
        Assert.NotEqual(
            UsenetStreamingClient.GetPoolConfigFingerprint(firstConfig),
            UsenetStreamingClient.GetPoolConfigFingerprint(disabledReadyFloors));

        const string playbackProvider =
            """{"Providers":[{"Type":1,"Host":"news.example","Port":563,"UseSsl":true,"User":"user","Pass":"pass","MaxConnections":10}]}""";
        var defaultPlaybackReserve = WithValues(
            ("usenet.providers", playbackProvider));
        var changedPlaybackReserve = WithValues(
            ("usenet.providers", playbackProvider),
            ("usenet.playback-reserved-connections", "1"));
        Assert.NotEqual(
            UsenetStreamingClient.GetPoolConfigFingerprint(defaultPlaybackReserve),
            UsenetStreamingClient.GetPoolConfigFingerprint(changedPlaybackReserve));
    }

    [Theory]
    [InlineData(null, "full", false)]
    [InlineData("", "full", false)]
    [InlineData("full", "full", false)]
    [InlineData("sampled", "sampled", true)]
    [InlineData(" SAMPLED ", "sampled", true)]
    [InlineData("invalid", "full", false)]
    public void EnsureArticleExistenceModeDefaultsToFullAndAcceptsSampled(
        string? configuredValue,
        string expectedMode,
        bool expectedSampled)
    {
        var config = configuredValue is null
            ? new ConfigManager()
            : WithValues(("api.ensure-article-existence-mode", configuredValue));

        Assert.Equal(expectedMode, config.GetEnsureArticleExistenceMode());
        Assert.Equal(expectedSampled, config.IsSampledArticleExistenceEnabled());
    }

    [Fact]
    public void EnsureArticleExistenceStreamingModeResolvesIndependentlyFromLibraryImports()
    {
        var config = WithValues(
            ("api.ensure-article-existence-mode", "full"),
            ("api.ensure-article-existence-streaming-mode", "sampled"));

        Assert.Equal("full", config.GetEnsureArticleExistenceMode());
        Assert.Equal("sampled", config.GetEnsureArticleExistenceStreamingMode());
        Assert.False(config.IsSampledArticleExistenceEnabled(isDirectStream: false));
        Assert.True(config.IsSampledArticleExistenceEnabled(isDirectStream: true));
    }

    [Theory]
    [InlineData(null, 1024)]
    [InlineData("", 1024)]
    [InlineData("50", 128)]
    [InlineData("512", 512)]
    [InlineData("1000", 1000)]
    [InlineData("9999", 4096)]
    [InlineData("abc", 1024)]
    public void EnsureArticleExistenceSampleCountDefaultsAndClamps(string? raw, int expected)
    {
        var config = raw is null
            ? new ConfigManager()
            : WithValues(("api.ensure-article-existence-sample-count", raw));

        Assert.Equal(expected, config.GetEnsureArticleExistenceSampleCount());
    }

    private static ConfigManager WithValues(params (string Key, string Value)[] values)
    {
        var config = new ConfigManager();
        config.UpdateValues(values.Select(x => new ConfigItem
        {
            ConfigName = x.Key,
            ConfigValue = x.Value,
        }).ToList());
        return config;
    }

    private static UsenetProviderConfig ProviderConfig(int providerCount, int connectionsPerProvider)
    {
        return new UsenetProviderConfig
        {
            Providers = Enumerable.Range(0, providerCount).Select(index =>
                new UsenetProviderConfig.ConnectionDetails
                {
                    Id = Guid.NewGuid().ToString(),
                    Type = ProviderType.Pooled,
                    Host = $"news-{index}.example",
                    Port = 563,
                    UseSsl = true,
                    User = "user",
                    Pass = "pass",
                    MaxConnections = connectionsPerProvider,
                }).ToList(),
        };
    }
}
