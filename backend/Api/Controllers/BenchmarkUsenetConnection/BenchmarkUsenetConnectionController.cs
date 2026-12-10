using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Queue;
using NzbWebDAV.Services;
using NzbWebDAV.Services.Benchmark;

namespace NzbWebDAV.Api.Controllers.BenchmarkUsenetConnection;

[ApiController]
[Route("api/benchmark-usenet-connection")]
public class BenchmarkUsenetConnectionController(
    UsenetBenchmarkService benchmarkService,
    BenchmarkGate benchmarkGate,
    ActiveReadRegistry activeReads,
    QueueManager queueManager,
    HealthRecheckCoordinator healthRecheckCoordinator,
    UsenetStreamingClient usenetClient
) : BaseApiController
{
    private static readonly HashSet<string> PostOnly = new([HttpMethods.Post], StringComparer.OrdinalIgnoreCase);

    protected override IReadOnlySet<string>? AllowedMethods => PostOnly;

    private async Task<BenchmarkUsenetConnectionResponse> BenchmarkAsync(BenchmarkUsenetConnectionRequest request)
    {
        if (request.Type == ProviderType.HealthChecksOnly && request.Mode != BenchmarkMode.Health)
        {
            return new BenchmarkUsenetConnectionResponse
            {
                Status = false,
                Error = "Health Checks Only providers can only run the STAT health benchmark."
            };
        }

        if (!benchmarkGate.TryEnter(out var pause))
        {
            return new BenchmarkUsenetConnectionResponse
            {
                Status = false,
                Error = "Another provider benchmark is already running. Wait for it to finish before starting a new one."
            };
        }

        try
        {
            // Pause the download queue + background verifiers for the duration so
            // the test gets the provider's full connection budget. The gate is
            // released on dispose — including on cancel or error.
            using (pause!)
            {
                // Ask any in-flight background health check to pause immediately instead
                // of waiting for its 500 ms monitor tick, and give it a brief moment to
                // release its sockets before we trim idle pool connections.
                if (healthRecheckCoordinator.ActiveRun is not null)
                {
                    healthRecheckCoordinator.RequestPause();
                    for (var waited = 0; waited < 10 && healthRecheckCoordinator.ActiveRun is not null; waited++)
                        await Task.Delay(25, HttpContext.RequestAborted).ConfigureAwait(false);
                }

                // Suspend pool prewarming and close idle sockets across all
                // providers for the duration so SweepLoop does not reopen warm
                // sockets mid-benchmark, then give NNTP servers a brief settle
                // window to clear closed sessions. Active reads are left alone.
                using var prewarmSuspension = usenetClient.SuspendIdlePrewarming(null);
                await Task.Delay(500, HttpContext.RequestAborted).ConfigureAwait(false);

                // Activity we can't pause — a download already mid-flight, live
                // streams, or a health check still winding down — still uses
                // connections; capture it so we can flag it.
                var streamsActive = activeReads.Count;
                var (inProgressItem, _) = queueManager.GetInProgressQueueItem();
                var healthCheckActive = healthRecheckCoordinator.ActiveRun is not null;

                var result = await benchmarkService.RunAsync(
                    request.ToConnectionDetails(),
                    request.MaxConnections,
                    request.Intensity,
                    request.Mode,
                    HttpContext.RequestAborted,
                    request.IsMetered
                ).ConfigureAwait(false);

                if (inProgressItem != null || streamsActive > 0 || healthCheckActive)
                {
                    var bits = new List<string>();
                    if (inProgressItem != null) bits.Add("a download was still finishing");
                    if (streamsActive > 0) bits.Add($"{streamsActive} active stream{(streamsActive == 1 ? "" : "s")}");
                    if (healthCheckActive) bits.Add("a background health check was still pausing");
                    result.Warnings.Insert(0,
                        $"Heads up: {string.Join(" and ", bits)} during the test — those connections couldn't be paused, " +
                        "so the numbers may read a little low. Re-run when fully idle for the cleanest result.");
                }

                return new BenchmarkUsenetConnectionResponse { Status = true, Result = result };
            }
        }
        catch (CouldNotConnectToUsenetException)
        {
            return new BenchmarkUsenetConnectionResponse
            {
                Status = false,
                Error = "Couldn't connect to the provider. Check the host, port and SSL settings."
            };
        }
        catch (CouldNotLoginToUsenetException)
        {
            return new BenchmarkUsenetConnectionResponse
            {
                Status = false,
                Error = "Couldn't log in to the provider. Check the username and password."
            };
        }
        catch (TimeoutException)
        {
            return new BenchmarkUsenetConnectionResponse
            {
                Status = false,
                Error = "Connection to the provider timed out. Check the host, port, SSL settings and network."
            };
        }
    }

    protected override async Task<IActionResult> HandleRequest()
    {
        var request = new BenchmarkUsenetConnectionRequest(HttpContext);
        var response = await BenchmarkAsync(request).ConfigureAwait(false);
        return Ok(response);
    }
}
