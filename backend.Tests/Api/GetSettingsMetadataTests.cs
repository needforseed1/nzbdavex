using NzbWebDAV.Api.Controllers.GetSettingsMetadata;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Tests.Api;

public class GetSettingsMetadataTests
{
    [Fact]
    public void StoredBlanksUseRuntimeDefaultsUnlessBlankHasMeaning()
    {
        var config = WithValues(
            ("play.total-budget-seconds", ""),
            ("indexers.instances", ""),
            ("usenet.max-queue-connections", ""),
            ("usenet.playback-reserved-connections", ""),
            ("general.base-url", ""));

        Assert.Equal("30", GetSettingsMetadataController.ResolveEffectiveValue(
            "play.total-budget-seconds", "", config));
        Assert.Equal(SettingsRegistry.Defaults["indexers.instances"],
            GetSettingsMetadataController.ResolveEffectiveValue("indexers.instances", "", config));
        Assert.Equal("", GetSettingsMetadataController.ResolveEffectiveValue(
            "usenet.max-queue-connections", "", config));
        Assert.Equal("", GetSettingsMetadataController.ResolveEffectiveValue(
            "usenet.playback-reserved-connections", "", config));
        Assert.Equal("", GetSettingsMetadataController.ResolveEffectiveValue(
            "general.base-url", "", config));
    }

    [Theory]
    [InlineData("webdav.pass")]
    [InlineData("rclone.pass")]
    [InlineData("plex.token")]
    public void PasswordValuesAreAlwaysMasked(string key)
    {
        Assert.Equal("", GetSettingsMetadataController.ResolveEffectiveValue(
            key, "stored-secret", new ConfigManager()));
    }

    [Fact]
    public void ReadAheadMetadataReflectsLegacyValueUntilReplacementIsStored()
    {
        var config = WithValues(("usenet.article-buffer-size", "40"));

        Assert.Equal("40", GetSettingsMetadataController.ResolveEffectiveValue(
            "usenet.read-ahead-mb", null, config));
        Assert.Equal("96", GetSettingsMetadataController.ResolveEffectiveValue(
            "usenet.read-ahead-mb", "96", config));
    }

    [Theory]
    [InlineData("usenet.max-queue-connections")]
    [InlineData("usenet.warm-validation-concurrency")]
    [InlineData("usenet.pipelining.health.lanes")]
    public void RetiredConnectionLimitsAppearAutomaticEvenWhenStoredWithOverrides(string key)
    {
        Assert.Equal("", GetSettingsMetadataController.ResolveEffectiveValue(
            key, "25", new ConfigManager()));
    }

    [Fact]
    public void RetiredProviderQualificationOffValueAppearsEnabled()
    {
        Assert.Equal("true", GetSettingsMetadataController.ResolveEffectiveValue(
            "usenet.pipelining.health.provider-qualification.enabled", "false", new ConfigManager()));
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
}
