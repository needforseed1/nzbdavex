using NzbWebDAV.Config;

namespace NzbWebDAV.Tests.Config;

public class SettingsRegistryTests
{
    [Fact]
    public void EveryNumericSettingHasAnExplicitRange()
    {
        var numericKeys = SettingsRegistry.Defaults
            .Where(x => long.TryParse(x.Value, out _))
            .Select(x => x.Key)
            .Append("usenet.max-queue-connections")
            .Append("usenet.playback-reserved-connections");

        foreach (var key in numericKeys)
            Assert.True(SettingsRegistry.Ranges.ContainsKey(key), $"Missing range for {key}");
    }

    [Fact]
    public void EveryRangeAndChoiceBelongsToAWritableSetting()
    {
        foreach (var key in SettingsRegistry.Ranges.Keys.Concat(SettingsRegistry.Choices.Keys))
            Assert.True(SettingsRegistry.TryGetValidationDefault(key, out _), $"Unknown validation key {key}");
    }
}
