using Microsoft.AspNetCore.Http;
using NzbWebDAV.Api.Controllers.UpdateConfig;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Tests.Api;

public class UpdateConfigValidationTests
{
    [Fact]
    public void SettingsSaveResetsRetiredConnectionOverridesToAutomatic()
    {
        var items = new List<ConfigItem>
        {
            new() { ConfigName = "usenet.max-queue-connections", ConfigValue = "12" },
            new() { ConfigName = "usenet.warm-validation-concurrency", ConfigValue = "400" },
            new() { ConfigName = "usenet.pipelining.health.lanes", ConfigValue = "16" },
            new() { ConfigName = "usenet.pipelining.health.provider-qualification.enabled", ConfigValue = "false" },
            new() { ConfigName = "usenet.playback-reserved-connections", ConfigValue = "50" },
        };

        UpdateConfigController.NormalizeAutomaticUsenetSettings(items);

        Assert.Equal("", items[0].ConfigValue);
        Assert.Equal("", items[1].ConfigValue);
        Assert.Equal("", items[2].ConfigValue);
        Assert.Equal("true", items[3].ConfigValue);
        Assert.Equal("50", items[4].ConfigValue);
    }

    [Fact]
    public void RuntimeConfigReconcilesAcceptedValuesEvenWhenDatabaseValueWasUnchanged()
    {
        var config = new NzbWebDAV.Config.ConfigManager();
        config.UpdateValues([
            new ConfigItem
            {
                ConfigName = "plex.base-url",
                ConfigValue = "https://old-plex.example",
            },
        ]);
        var acceptedRequest = new List<ConfigItem>
        {
            new()
            {
                ConfigName = "plex.base-url",
                ConfigValue = "http://new-plex.example:32400",
            },
        };

        UpdateConfigController.ReconcileRuntimeConfig(config, acceptedRequest);

        Assert.Equal("http://new-plex.example:32400", config.GetPlexBaseUrl());
    }

    [Fact]
    public void QueueConnectionLimitAcceptsAutomaticButRejectsInvalidText()
    {
        ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = "usenet.max-queue-connections", ConfigValue = "" },
        ]);

        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem { ConfigName = "usenet.max-queue-connections", ConfigValue = "invalid" },
            ]));
    }

    [Theory]
    [InlineData("usenet.max-queue-connections")]
    [InlineData("usenet.playback-reserved-connections")]
    [InlineData("usenet.warm-validation-concurrency")]
    public void OptionalConnectionLimitsAcceptWhitespaceAsAutomatic(string key)
    {
        ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = key, ConfigValue = " \t " },
        ]);

        Assert.Throws<BadHttpRequestException>(() => ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = "usenet.max-download-connections", ConfigValue = " \t " },
        ]));
    }

    [Fact]
    public void WarmValidationConnectionsAcceptAutomaticAndValuesAboveFormerLimit()
    {
        ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = "usenet.warm-validation-concurrency", ConfigValue = "" },
        ]);
        ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = "usenet.warm-validation-concurrency", ConfigValue = "1024" },
        ]);

        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem { ConfigName = "usenet.warm-validation-concurrency", ConfigValue = "2147483648" },
            ]));
    }

    [Fact]
    public void PlaybackReservationAllowsZeroAndValuesAboveFormerLimit()
    {
        ConfigUpdateValidator.Validate([
            new ConfigItem
            {
                ConfigName = "usenet.playback-reserved-connections",
                ConfigValue = "",
            },
        ]);
        ConfigUpdateValidator.Validate([
            new ConfigItem
            {
                ConfigName = "usenet.playback-reserved-connections",
                ConfigValue = "0",
            },
        ]);
        ConfigUpdateValidator.Validate([
            new ConfigItem
            {
                ConfigName = "usenet.playback-reserved-connections",
                ConfigValue = "1024",
            },
        ]);

        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem
                {
                    ConfigName = "usenet.playback-reserved-connections",
                    ConfigValue = "2147483648",
                },
            ]));
    }

    [Theory]
    [InlineData("usenet.pipelining.depth")]
    [InlineData("usenet.pipelining.health.depth")]
    public void PipelineDepthSettingsSupportUpTo64(string key)
    {
        ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = key, ConfigValue = "64" },
        ]);

        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem { ConfigName = key, ConfigValue = "65" },
            ]));
    }

    [Fact]
    public void ProviderPipelineDepthOverridesSupportUpTo64()
    {
        ConfigUpdateValidator.Validate([
            new ConfigItem
            {
                ConfigName = "usenet.providers",
                ConfigValue = """
                    {"Providers":[{"Id":"11111111-1111-1111-1111-111111111111","Type":0,"Host":"news.example","Port":563,"UseSsl":true,"User":"u","Pass":"p","MaxConnections":10,"PipeliningDepth":64,"HealthPipeliningDepth":64}]}
                    """,
            },
        ]);

        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem
                {
                    ConfigName = "usenet.providers",
                    ConfigValue = """
                        {"Providers":[{"Id":"11111111-1111-1111-1111-111111111111","Type":0,"Host":"news.example","Port":563,"UseSsl":true,"User":"u","Pass":"p","MaxConnections":10,"PipeliningDepth":65}]}
                        """,
                },
            ]));
    }

    [Theory]
    [InlineData("usenet.ready-connections.primary")]
    [InlineData("usenet.ready-connections.health")]
    public void ReadyConnectionFloorsAcceptZeroAndValuesAboveFormerLimit(string key)
    {
        ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = key, ConfigValue = "0" },
        ]);
        ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = key, ConfigValue = "1024" },
        ]);

        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem { ConfigName = key, ConfigValue = "2147483648" },
            ]));
    }

    [Fact]
    public void ReadyConnectionPrewarmingRequiresABoolean()
    {
        ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = "usenet.ready-connections.enabled", ConfigValue = "false" },
        ]);

        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem { ConfigName = "usenet.ready-connections.enabled", ConfigValue = "disabled" },
            ]));
    }

    [Theory]
    [InlineData("play.total-budget-seconds", "1")]
    [InlineData("preflight.max-attempts", "0")]
    [InlineData("maintenance.remove-orphaned-schedule-time", "1440")]
    [InlineData("variants.max-per-group", "51")]
    public void RejectsValuesOutsideRuntimeAndUiRanges(string key, string value)
    {
        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem { ConfigName = key, ConfigValue = value },
            ]));
    }

    [Fact]
    public void RejectsUnknownKeysButAcceptsIntentionalInternalSettings()
    {
        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem { ConfigName = "play.total-buget-seconds", ConfigValue = "30" },
            ]));

        ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = "api.strm-key", ConfigValue = "internal-key" },
            new ConfigItem { ConfigName = "api.lazy-rar-parsing", ConfigValue = "true" },
        ]);
    }

    [Theory]
    [InlineData("watchtower.enabled")]
    [InlineData("watchtower.resolve-concurrency")]
    [InlineData("warden.hide-dead")]
    [InlineData("warden.max-source-entries")]
    public void RejectsRetiredFeatureSettings(string key)
    {
        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem { ConfigName = key, ConfigValue = "true" },
            ]));
    }

    [Fact]
    public void AcceptsDotNetSpecificSearchRegex()
    {
        ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = "search.exclude-patterns", ConfigValue = "(?-i:Foo)" },
        ]);
    }

    [Fact]
    public void RejectsInvalidSearchRegexBeforePersistence()
    {
        var exception = Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem { ConfigName = "search.exclude-patterns", ConfigValue = "[unterminated" },
            ]));

        Assert.Contains("line 1", exception.Message);
    }

    [Fact]
    public void RejectsProviderValuesThatCouldBreakPoolConstruction()
    {
        var exception = Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem
                {
                    ConfigName = "usenet.providers",
                    ConfigValue = """
                        {"Providers":[{"Id":"11111111-1111-1111-1111-111111111111","Type":1,"Host":"news.example","Port":70000,"UseSsl":true,"User":"u","Pass":"p","MaxConnections":0}]}
                        """,
                },
            ]));

        Assert.Contains("ports", exception.Message);
    }

    [Fact]
    public void RejectsCaseInsensitiveDuplicateIndexerNames()
    {
        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem
                {
                    ConfigName = "indexers.instances",
                    ConfigValue = """
                        {"Indexers":[
                          {"Id":"11111111-1111-1111-1111-111111111111","Name":"Main","Url":"https://one.example","ApiKey":"a"},
                          {"Id":"22222222-2222-2222-2222-222222222222","Name":"main","Url":"https://two.example","ApiKey":"b"}
                        ]}
                        """,
                },
            ]));
    }

    [Theory]
    [InlineData("usenet.providers", "{\"Providers\":[null]}")]
    [InlineData("indexers.instances", "{\"Indexers\":[null]}")]
    [InlineData("profiles.instances", "{\"Profiles\":[null]}")]
    [InlineData("arr.instances", "{\"RadarrInstances\":[null],\"SonarrInstances\":[],\"QueueRules\":[]}")]
    public void RejectsNullRowsInEmbeddedModels(string key, string value)
    {
        Assert.Throws<BadHttpRequestException>(() =>
            ConfigUpdateValidator.Validate([
                new ConfigItem { ConfigName = key, ConfigValue = value },
            ]));
    }
}
