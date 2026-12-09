using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NzbWebDAV.Api.SabControllers.AddFile;
using NzbWebDAV.Api.SabControllers.AddUrl;
using NzbWebDAV.Api.SabControllers.GetCategories;
using NzbWebDAV.Api.SabControllers.GetConfig;
using NzbWebDAV.Api.SabControllers.GetFullStatus;
using NzbWebDAV.Api.SabControllers.GetHistory;
using NzbWebDAV.Api.SabControllers.GetQueue;
using NzbWebDAV.Api.SabControllers.GetStatus;
using NzbWebDAV.Api.SabControllers.GetVersion;
using NzbWebDAV.Api.SabControllers.RemoveFromHistory;
using NzbWebDAV.Api.SabControllers.RemoveFromQueue;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Extensions;
using NzbWebDAV.Queue;
using NzbWebDAV.Utils;
using NzbWebDAV.Websocket;
using Serilog;

namespace NzbWebDAV.Api.SabControllers;

[ApiController]
[Route("api")]
public class SabApiController(
    DavDatabaseClient dbClient,
    ConfigManager configManager,
    QueueManager queueManager,
    WebsocketManager websocketManager,
    NzbWebDAV.Services.ProviderUsageTracker providerUsageTracker,
    NzbWebDAV.Services.IndexerHitTracker hitTracker,
    NzbWebDAV.Services.NewznabRateLimiter rateLimiter,
    SabUrlFetchCoalescer sabUrlFetchCoalescer
) : ControllerBase
{
    [HttpGet]
    [HttpPost]
    public async Task<IActionResult> HandleApiRequests()
    {
        var requestTimer = Stopwatch.StartNew();
        var queryMode = HttpContext.GetQueryParam("mode");
        var isMultipartUpload = HttpContext.Request.ContentType?.StartsWith(
            "multipart/form-data", StringComparison.OrdinalIgnoreCase) == true;
        var isIntake = queryMode is "addfile" or "addurl" || isMultipartUpload;
        if (isIntake)
        {
            Log.Information(
                "queue-intake request stage=received mode={Mode} contentLength={ContentLength}",
                queryMode ?? "form", HttpContext.Request.ContentLength);
            queueManager.BeginQueuePrewarm();
        }

        try
        {
            var controller = GetController();
            if (isIntake)
                Log.Information("queue-intake request stage=routed mode={Mode} ms={ElapsedMs}",
                    queryMode ?? "form", requestTimer.ElapsedMilliseconds);
            var result = await controller.HandleRequest().ConfigureAwait(false);
            if (isIntake)
                Log.Information("queue-intake request stage=done mode={Mode} ms={ElapsedMs}",
                    queryMode ?? "form", requestTimer.ElapsedMilliseconds);
            return result;
        }
        catch (BadHttpRequestException e)
        {
            return BadRequest(new SabBaseResponse()
            {
                Status = false,
                Error = e.Message
            });
        }
        catch (UnauthorizedAccessException e)
        {
            return Unauthorized(new SabBaseResponse()
            {
                Status = false,
                Error = e.Message
            });
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // The client gave up, for example on a slow indexer during addurl.
            // Nobody reads the response, and a timeout is not a server error.
            Log.Debug("SAB API request mode={Mode} was cancelled by the client.", queryMode ?? "form");
            return new EmptyResult();
        }
        catch (Exception e)
        {
            // The response carries only the outer message, which for database
            // errors is EF's generic text. Log the full exception.
            Log.Error(e, "SAB API request mode={Mode} failed.", queryMode ?? "form");
            return StatusCode(500, new SabBaseResponse()
            {
                Status = false,
                Error = e.Message
            });
        }
    }

    public BaseController GetController()
    {
        switch (HttpContext.GetRequestParam("mode"))
        {
            case "version":
                return new GetVersionController(
                    HttpContext, configManager);
            case "status":
                return new GetStatusController(
                    HttpContext, configManager);
            case "get_cats":
                return new GetCategoriesController(
                    HttpContext, configManager);
            case "get_config":
                return new GetConfigController(
                    HttpContext, configManager);
            case "health_recovery_target":
                return new HealthRecoveryTarget.HealthRecoveryTargetController(HttpContext, dbClient, configManager);
            case "fullstatus":
                return new GetFullStatusController(
                    HttpContext, configManager);
            case "addfile":
                return new AddFileController(
                    HttpContext, dbClient, queueManager, configManager, websocketManager);
            case "addurl":
                return new AddUrlController(
                    HttpContext, dbClient, queueManager, configManager, websocketManager, hitTracker, rateLimiter,
                    sabUrlFetchCoalescer);

            case "queue" when HttpContext.GetRequestParam("name") == "delete":
                return new RemoveFromQueueController(
                    HttpContext, dbClient, queueManager, configManager, websocketManager);
            case "queue":
                return new GetQueueController(
                    HttpContext, dbClient, queueManager, configManager, providerUsageTracker);

            case "history" when HttpContext.GetRequestParam("name") == "delete":
                return new RemoveFromHistoryController(
                    HttpContext, dbClient, configManager, websocketManager, providerUsageTracker);
            case "history":
                return new GetHistoryController(
                    HttpContext, dbClient, configManager, providerUsageTracker, queueManager);

            default:
                throw new BadHttpRequestException("Invalid mode");
        }
    }

    public abstract class BaseController(HttpContext httpContext, ConfigManager configManager) : ControllerBase
    {
        public Task<IActionResult> HandleRequest()
        {
            if (RequiresAuthentication)
            {
                var apiKey = httpContext.GetRequestApiKey();
                if (apiKey == null)
                    throw new UnauthorizedAccessException("API Key Required");
                if (!SabRequestSource.IsValidApiKey(
                    apiKey,
                    configManager.GetApiKey(),
                    EnvironmentUtil.GetRequiredVariable("FRONTEND_BACKEND_API_KEY")
                ))
                    throw new UnauthorizedAccessException("API Key Incorrect");
            }

            return Handle();
        }

        protected virtual bool RequiresAuthentication => true;
        protected abstract Task<IActionResult> Handle();
    }
}
