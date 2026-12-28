using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SIContentService.Contract.Models;
using SIContentService.Exceptions;
using SIContentService.Middlewares;
using System.Net;

namespace SIContentService.UnitTests.Services;

internal sealed class ErrorHandlingMiddlewareTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task DiskFull_LogsUnderlyingException(bool wrapped)
    {
        var diskFull = new DiskFullException();
        var logger = new RecordingLogger();
        var middleware = new ErrorHandlingMiddleware(
            _ => throw (wrapped
                ? new ServiceException(WellKnownSIContentServiceErrorCode.StorageFull, HttpStatusCode.InsufficientStorage, diskFull)
                : diskFull),
            logger);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.Multiple(() =>
        {
            Assert.That(context.Response.StatusCode, Is.EqualTo((int)HttpStatusCode.InsufficientStorage));
            Assert.That(logger.Exception, Is.SameAs(diskFull));
            Assert.That(logger.Level, Is.EqualTo(LogLevel.Warning));
        });
    }

    private sealed class RecordingLogger : ILogger<ErrorHandlingMiddleware>
    {
        public Exception? Exception { get; private set; }
        public LogLevel Level { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Level = logLevel;
            Exception = exception;
        }
    }

    private sealed class DiskFullException : IOException
    {
        public DiskFullException() => HResult = unchecked((int)0x80070000) | (OperatingSystem.IsWindows() ? 112 : 28);
    }
}
