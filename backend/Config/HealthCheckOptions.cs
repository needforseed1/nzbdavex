using System.Globalization;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Config;

public sealed record HealthCheckOptions(
    bool Enabled, int Connections, bool WindowEnabled, TimeOnly Start, TimeOnly End, TimeZoneInfo TimeZone,
    int RecheckIntervalDays = 7)
{
    public static HealthCheckOptions Read(ConfigManager config) => new(
        ParseBool(config.GetConfigValue("repair.enable"), false),
        ParseInt(config.GetConfigValue("repair.connections"), 2, 1, 64),
        ParseBool(config.GetConfigValue("repair.window.enabled"), false),
        ParseTimeOrDefault(config.GetConfigValue("repair.window.start"), new TimeOnly(1, 0)),
        ParseTimeOrDefault(config.GetConfigValue("repair.window.end"), new TimeOnly(7, 0)),
        ParseTimeZoneOrDefault(config.GetConfigValue("repair.window.timezone")),
        ParseInt(config.GetConfigValue("repair.interval-days"), 7, 1, 365));

    public static TimeOnly ParseTime(string value) =>
        TimeOnly.ParseExact(value, "HH:mm", CultureInfo.InvariantCulture);

    private static bool ParseBool(string? value, bool fallback) =>
        StringUtil.EmptyToNull(value) is { } text && bool.TryParse(text, out var parsed) ? parsed : fallback;

    private static int ParseInt(string? value, int fallback, int min, int max) =>
        StringUtil.EmptyToNull(value) is { } text && int.TryParse(text, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, min, max)
            : fallback;

    private static TimeOnly ParseTimeOrDefault(string? value, TimeOnly fallback) =>
        StringUtil.EmptyToNull(value) is { } text
        && TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : fallback;

    private static TimeZoneInfo ParseTimeZoneOrDefault(string? value)
    {
        if (StringUtil.EmptyToNull(value) is not { } text) return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(text); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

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
