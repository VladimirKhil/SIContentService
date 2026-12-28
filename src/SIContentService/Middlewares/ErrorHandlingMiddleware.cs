using SIContentService.Contract.Models;
using SIContentService.Exceptions;
using SIContentService.Helpers;
using System.Net;

namespace SIContentService.Middlewares;

/// <summary>
/// Handles exceptions and creates corresponsing service responses.
/// </summary>
internal sealed class ErrorHandlingMiddleware(RequestDelegate next, ILogger<ErrorHandlingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (ServiceException exc)
        {
            if (exc.ErrorCode == WellKnownSIContentServiceErrorCode.StorageFull && exc.InnerException != null)
            {
                logger.LogWarning(exc.InnerException, "Storage is full: {error}", exc.InnerException.Message);
            }

            context.Response.StatusCode = (int)exc.StatusCode;
            await context.Response.WriteAsJsonAsync(new SIContentServiceError { ErrorCode = exc.ErrorCode });
        }
        catch (IOException exc) when (FileSystemErrors.IsDiskFull(exc))
        {
            logger.LogWarning(exc, "Storage is full: {error}", exc.Message);
            context.Response.StatusCode = (int)HttpStatusCode.InsufficientStorage;
            await context.Response.WriteAsJsonAsync(new SIContentServiceError { ErrorCode = WellKnownSIContentServiceErrorCode.StorageFull });
        }
    }
}
