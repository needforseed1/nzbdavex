using NzbWebDAV.Config;
using NzbWebDAV.Models;

namespace NzbWebDAV.Services.Benchmark;

public sealed class BenchmarkAllProviderInput
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public ProviderType Type { get; set; } = ProviderType.Pooled;
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public bool UseSsl { get; set; }
    public string User { get; set; } = "";
    public string Pass { get; set; } = "";
    public int MaxConnections { get; set; } = 10;
    public bool PrepOnly { get; set; }
    public bool IsMetered { get; set; }

    public UsenetProviderConfig.ConnectionDetails ToConnectionDetails() => new()
    {
        Host = Host.Trim(),
        User = User.Trim(),
        Pass = Pass,
        Port = Port,
        UseSsl = UseSsl,
        MaxConnections = 1,
        Type = ProviderType.Disabled,
    };
}

public sealed class BenchmarkAllActiveStep
{
    public int StepIndex { get; set; }
    public int TotalSteps { get; set; }
    public string ProviderId { get; set; } = "";
    public string ProviderLabel { get; set; } = "";
    public string Mode { get; set; } = "speed";
}

public sealed class BenchmarkAllSpeedOutcome
{
    public int? RecommendedConnections { get; set; }
    public double? BestMbPerSec { get; set; }
    public List<BenchmarkSweepPoint> Sweep { get; set; } = [];
    public int? ProviderCap { get; set; }
    public double? LatencyAvgMs { get; set; }
    public long DataUsedBytes { get; set; }
    public List<string> Warnings { get; set; } = [];
    public string? Error { get; set; }
}

public sealed class BenchmarkAllStartupOutcome
{
    public bool Tested { get; set; }
    public bool RecommendPlaybackPipelining { get; set; }
    public int RecommendedDepth { get; set; }
    public double NonPipelinedFirstMs { get; set; }
    public double NonPipelinedReadyMs { get; set; }
    public List<BenchmarkStartupPipeliningPoint> Pipelined { get; set; } = [];
    public long DataUsedBytes { get; set; }
    public List<string> Warnings { get; set; } = [];
    public string? Error { get; set; }
}

public sealed class BenchmarkAllHealthOutcome
{
    public bool Tested { get; set; }
    public bool Reliable { get; set; }
    public int RecommendedDepth { get; set; }
    public bool AnyFound { get; set; }
    public double? LatencyAvgMs { get; set; }
    public List<string> Warnings { get; set; } = [];
    public string? Error { get; set; }
}

public sealed class BenchmarkAllProviderOutcome
{
    public string ProviderId { get; set; } = "";
    public string ProviderLabel { get; set; } = "";
    public BenchmarkAllSpeedOutcome? Speed { get; set; }
    public BenchmarkAllStartupOutcome? Startup { get; set; }
    public BenchmarkAllHealthOutcome? Health { get; set; }
}

public sealed class BenchmarkAllStatusSnapshot
{
    public string RunId { get; set; } = "";
    public string State { get; set; } = "idle"; // idle | running | completed | cancelled | failed
    public string Intensity { get; set; } = "quick";
    public bool IncludeMeteredBodyTests { get; set; }
    public DateTimeOffset? StartedAtUtc { get; set; }
    public DateTimeOffset? FinishedAtUtc { get; set; }
    public int TotalSteps { get; set; }
    public int CompletedSteps { get; set; }
    public BenchmarkAllActiveStep? ActiveStep { get; set; }
    public BenchmarkProgressUpdate? StepProgress { get; set; }
    public Dictionary<string, BenchmarkAllProviderOutcome> Outcomes { get; set; } = new(StringComparer.Ordinal);
    public string? Error { get; set; }
}
