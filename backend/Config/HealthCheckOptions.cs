using System.Globalization;

namespace NzbWebDAV.Config;

public sealed record HealthCheckOptions(
    bool Enabled, int Connections, bool WindowEnabled, TimeOnly Start, TimeOnly End, TimeZoneInfo TimeZone,
    int RecheckIntervalDays = 7)
{
    public static HealthCheckOptions Read(ConfigManager config) => new(
        bool.Parse(config.GetConfigValue("repair.enable") ?? "false"),
        int.Parse(config.GetConfigValue("repair.connections") ?? "2", CultureInfo.InvariantCulture),
        bool.Parse(config.GetConfigValue("repair.window.enabled") ?? "false"),
        ParseTime(config.GetConfigValue("repair.window.start") ?? "01:00"),
        ParseTime(config.GetConfigValue("repair.window.end") ?? "07:00"),
        TimeZoneInfo.FindSystemTimeZoneById(config.GetConfigValue("repair.window.timezone") ?? "UTC"),
        int.Parse(config.GetConfigValue("repair.interval-days") ?? "7", CultureInfo.InvariantCulture));

    public static TimeOnly ParseTime(string value) =>
        TimeOnly.ParseExact(value, "HH:mm", CultureInfo.InvariantCulture);

    public bool Allows(DateTimeOffset now)
    {
        if (!WindowEnabled) return true;
        if (Start == End) return false;
        var time = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZone).DateTime);
        return Start < End ? time >= Start && time < End : time >= Start || time < End;
    }

    // Walk UTC minutes so skipped/repeated wall times obey the configured window
    // on both sides of a daylight-saving transition.
    public DateTimeOffset? NextOpening(DateTimeOffset now)
    {
        if (Allows(now)) return now;
        var minute = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 60 * 60).AddMinutes(1);
        for (var i = 0; i < 3 * 24 * 60; i++, minute = minute.AddMinutes(1))
            if (Allows(minute)) return minute;
        return null;
    }
}
