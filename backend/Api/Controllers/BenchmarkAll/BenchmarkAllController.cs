using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NzbWebDAV.Config;
using NzbWebDAV.Services.Benchmark;

namespace NzbWebDAV.Api.Controllers.BenchmarkAll;

[ApiController]
[Route("api/benchmark-all")]
public sealed class BenchmarkAllController(
    BenchmarkAllCoordinator coordinator,
    ConfigManager configManager) : BaseApiController
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    protected override async Task<IActionResult> HandleRequest()
    {
        if (HttpMethods.IsGet(Request.Method))
        {
            return Ok(new BenchmarkAllResponse
            {
                Status = true,
                Snapshot = coordinator.GetSnapshot(),
            });
        }

        BenchmarkAllActionRequest? body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<BenchmarkAllActionRequest>(
                Request.Body, JsonOptions, HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new BadHttpRequestException("Invalid JSON request body.");
        }

        if (body is null)
            throw new BadHttpRequestException("Request body is required.");

        var action = body.Action?.Trim().ToLowerInvariant();
        if (action == "cancel")
        {
            var snapshot = coordinator.Cancel(body.RunId);
            return Ok(new BenchmarkAllResponse
            {
                Status = true,
                Snapshot = snapshot,
            });
        }

        if (action is not (null or "" or "start"))
            throw new BadHttpRequestException($"Unsupported benchmark-all action: {body.Action}");

        var intensity = string.Equals(body.Intensity, "thorough", StringComparison.OrdinalIgnoreCase)
            ? BenchmarkIntensity.Thorough
            : BenchmarkIntensity.Quick;

        var playbackLimit = body.PlaybackConnectionLimit is > 0
            ? body.PlaybackConnectionLimit.Value
            : configManager.GetMaxDownloadConnections();

        var providers = body.Providers is { Count: > 0 }
            ? body.Providers
            : BuildProvidersFromConfig(configManager);

        var (started, error, resultSnapshot) = coordinator.Start(
            providers,
            intensity,
            body.IncludeMeteredBodyTests,
            playbackLimit);

        return Ok(new BenchmarkAllResponse
        {
            Status = started,
            Error = error,
            Snapshot = resultSnapshot,
        });
    }

    private static List<BenchmarkAllProviderInput> BuildProvidersFromConfig(ConfigManager configManager)
    {
        var config = configManager.GetUsenetProviderConfig();
        return config.Providers.Select((p, idx) => new BenchmarkAllProviderInput
        {
            Id = p.Id,
            Label = !string.IsNullOrWhiteSpace(p.Nickname)
                ? p.Nickname.Trim()
                : !string.IsNullOrWhiteSpace(p.Host)
                    ? p.Host.Trim()
                    : $"Provider {idx + 1}",
            Type = p.Type,
            Host = p.Host,
            Port = p.Port,
            UseSsl = p.UseSsl,
            User = p.User,
            Pass = p.Pass,
            MaxConnections = p.MaxConnections,
            PrepOnly = p.PrepOnly,
            IsMetered = p.ByteLimit is > 0,
        }).ToList();
    }

    private sealed class BenchmarkAllActionRequest
    {
        public string? Action { get; set; }
        public string? RunId { get; set; }
        public string? Intensity { get; set; }
        public bool IncludeMeteredBodyTests { get; set; }
        public int? PlaybackConnectionLimit { get; set; }
        public List<BenchmarkAllProviderInput>? Providers { get; set; }
    }

    public sealed class BenchmarkAllResponse : BaseApiResponse
    {
        public BenchmarkAllStatusSnapshot? Snapshot { get; set; }
    }
}
