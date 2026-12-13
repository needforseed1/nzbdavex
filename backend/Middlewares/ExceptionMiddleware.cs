using Microsoft.AspNetCore.Http;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Services;
using NzbWebDAV.Utils;
using Serilog;

namespace NzbWebDAV.Middlewares;

public class ExceptionMiddleware(RequestDelegate next, HealthRecheckCoordinator? coordinator = null)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (Exception e) when (IsCausedByAbortedRequest(e, context))
        {
            // If the response has not started, we can write our custom response
            if (!context.Response.HasStarted)
            {
                context.Response.Clear();
                context.Response.StatusCode = 499; // Non-standard status code for client closed request
                await context.Response.WriteAsync("Client closed request.").ConfigureAwait(false);
            }
            else
            {
                context.Abort();
            }
        }
        catch (UsenetArticleNotFoundException e)
        {
            var filePath = GetRequestFilePath(context);
            Log.Error($"File `{filePath}` has missing articles: {e.Message}");

            if (!context.Response.HasStarted)
            {
                context.Response.Clear();
                context.Response.StatusCode = 404;
            }
            else
            {
                context.Abort();
            }
        }
        catch (SeekPositionNotFoundException e)
        {
            var filePath = GetRequestFilePath(context);
            var seekPosition = HttpByteRange.Parse(context.Request)?.Start?.ToString() ?? "unknown";
            if (e is ArticleContentMismatchException mismatch && context.Items["DavItem"] is DavItem item)
            {
                if (coordinator?.ContentChecks.Report(item.Id, mismatch) != false)
                    Log.Error("File {Path} could not seek to byte {Offset}. No provider returned matching article content",
                        filePath, seekPosition);
            }
            else
                Log.Error($"File `{filePath}` could not seek to byte position: {seekPosition}");

            if (!context.Response.HasStarted)
            {
                context.Response.Clear();
                context.Response.StatusCode = 404;
            }
            else
            {
                context.Abort();
            }
        }
        catch (Exception e) when (IsDavItemRequest(context))
        {
            var filePath = GetRequestFilePath(context);
            var seekPosition = HttpByteRange.Parse(context.Request)?.Start?.ToString() ?? "0";
            Log.Error($"File `{filePath}` could not be read from byte position: {seekPosition} " +
                      $"due to unhandled {e.GetType()}: {e.Message}");

            if (!context.Response.HasStarted)
            {
                context.Response.Clear();
                context.Response.StatusCode = 500;
            }
            else
            {
                context.Abort();
            }
        }
    }

    private bool IsCausedByAbortedRequest(Exception e, HttpContext context)
    {
        var isAffectedException = e is OperationCanceledException or EndOfStreamException;
        var isRequestAborted = context.RequestAborted.IsCancellationRequested ||
                               SigtermUtil.GetCancellationToken().IsCancellationRequested;
        return isAffectedException && isRequestAborted;
    }

    private static string GetRequestFilePath(HttpContext context)
    {
        return context.Items["DavItem"] is DavItem davItem
            ? davItem.Path
            : context.Request.Path;
    }

    private static bool IsDavItemRequest(HttpContext context)
    {
        return context.Items["DavItem"] is DavItem;
    }
}
