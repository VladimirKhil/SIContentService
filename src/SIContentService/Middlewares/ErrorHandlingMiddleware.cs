using SIContentService.Contract.Models;
using SIContentService.Exceptions;
using SIContentService.Helpers;
using System.Net;

namespace SIContentService.Middlewares;

/// <summary>
/// Handles exceptions and creates corresponsing service responses.
/// </summary>
internal sealed class ErrorHandlingMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (ServiceException exc)
        {
            context.Response.StatusCode = (int)exc.StatusCode;
            await context.Response.WriteAsJsonAsync(new SIContentServiceError { ErrorCode = exc.ErrorCode });
        }
        catch (IOException exc) when (FileSystemErrors.IsDiskFull(exc))
        {
            context.Response.StatusCode = (int)HttpStatusCode.InsufficientStorage;
            await context.Response.WriteAsJsonAsync(new SIContentServiceError { ErrorCode = WellKnownSIContentServiceErrorCode.StorageFull });
        }
    }
}
