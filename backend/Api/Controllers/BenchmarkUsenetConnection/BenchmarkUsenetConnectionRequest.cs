using Microsoft.AspNetCore.Http;
using NzbWebDAV.Config;
using NzbWebDAV.Models;
using NzbWebDAV.Services.Benchmark;

namespace NzbWebDAV.Api.Controllers.BenchmarkUsenetConnection;

public class BenchmarkUsenetConnectionRequest
{
    public string Host { get; init; }
    public string User { get; init; }
    public string Pass { get; init; }
    public int Port { get; init; }
    public bool UseSsl { get; init; }

    /// <summary>The provider's currently-configured max connections (the sweep probes a bit above it).</summary>
    public int MaxConnections { get; init; }

    public BenchmarkIntensity Intensity { get; init; }

    public BenchmarkMode Mode { get; init; }

    public bool IsMetered { get; init; }

    public ProviderType Type { get; init; }

    public BenchmarkUsenetConnectionRequest(HttpContext context)
    {
        var rawHost = context.Request.Form["host"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(rawHost))
            throw new BadHttpRequestException("Usenet host is required");
        Host = rawHost.Trim();

        var rawUser = context.Request.Form["user"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(rawUser))
            throw new BadHttpRequestException("Usenet user is required");
        User = rawUser.Trim();

        var rawPass = context.Request.Form["pass"].FirstOrDefault();
        if (string.IsNullOrEmpty(rawPass))
            throw new BadHttpRequestException("Usenet pass is required");
        Pass = rawPass;

        var port = context.Request.Form["port"].FirstOrDefault()
                   ?? throw new BadHttpRequestException("Usenet port is required");

        var useSsl = context.Request.Form["use-ssl"].FirstOrDefault()
                     ?? throw new BadHttpRequestException("Usenet use-ssl is required");

        if (!int.TryParse(port, out var portValue) || portValue is < 1 or > 65_535)
            throw new BadHttpRequestException("Usenet port must be between 1 and 65535");
        Port = portValue;

        UseSsl = !bool.TryParse(useSsl, out var useSslValue)
            ? throw new BadHttpRequestException("Invalid use-ssl value")
            : useSslValue;

        // Optional knobs — fall back to sensible defaults rather than rejecting.
        var maxConnections = context.Request.Form["max-connections"].FirstOrDefault();
        MaxConnections = int.TryParse(maxConnections, out var mc) && mc > 0 ? mc : 10;

        var intensity = context.Request.Form["intensity"].FirstOrDefault();
        Intensity = string.Equals(intensity, "thorough", StringComparison.OrdinalIgnoreCase)
            ? BenchmarkIntensity.Thorough
            : BenchmarkIntensity.Quick;

        Mode = ParseMode(context.Request.Form);

        var isMetered = context.Request.Form["is-metered"].FirstOrDefault();
        IsMetered = bool.TryParse(isMetered, out var metered) && metered;

        var providerType = context.Request.Form["provider-type"].FirstOrDefault();
        Type = int.TryParse(providerType, out var pt) && Enum.IsDefined(typeof(ProviderType), pt)
            ? (ProviderType)pt
            : ProviderType.Pooled;
    }

    private static BenchmarkMode ParseMode(IFormCollection form)
    {
        var explicitMode = form["mode"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(explicitMode))
        {
            return explicitMode.Trim().ToLowerInvariant() switch
            {
                "speed" => BenchmarkMode.Speed,
                "startup" => BenchmarkMode.Startup,
                "health" => BenchmarkMode.Health,
                _ => throw new BadHttpRequestException($"Invalid benchmark mode: {explicitMode}"),
            };
        }

        var healthOnly = bool.TryParse(form["health-only"].FirstOrDefault(), out var ho) && ho;
        if (healthOnly) return BenchmarkMode.Health;

        var startupOnly = bool.TryParse(form["startup-only"].FirstOrDefault(), out var so) && so;
        if (startupOnly) return BenchmarkMode.Startup;

        return BenchmarkMode.Speed;
    }

    public UsenetProviderConfig.ConnectionDetails ToConnectionDetails()
    {
        return new UsenetProviderConfig.ConnectionDetails
        {
            Host = Host,
            User = User,
            Pass = Pass,
            Port = Port,
            UseSsl = UseSsl,
            MaxConnections = 1,
            Type = ProviderType.Disabled
        };
    }
}
