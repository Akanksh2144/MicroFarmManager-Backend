using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MicroFarmManager.Api.Errors;

/// <summary>
/// Last line of defence for handlers that let an exception escape (raw SQL
/// paths, unexpected faults). Request-caused database errors become the same
/// 4xx problems SaveAsync returns; everything else is logged with the trace id
/// and answered with a generic 500 so no SQL, table or host names leak.
/// </summary>
internal sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        if (context.Response.HasStarted)
        {
            return false;
        }

        if (exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
        {
            // The client went away; there is nobody to answer.
            context.Response.StatusCode = 499;
            return true;
        }

        IResult? result = exception switch
        {
            DbUpdateConcurrencyException => PostgresProblems.Concurrency(),
            BadHttpRequestException bad => Results.Problem(
                title: "Bad request",
                detail: bad.Message,
                statusCode: bad.StatusCode),
            _ when FindPostgres(exception) is { } postgres && PostgresProblems.TryMap(postgres, out var mapped, logger) => mapped,
            _ => null,
        };

        if (result is null)
        {
            logger.LogError(exception, "Unhandled exception for {Method} {Path}.", context.Request.Method, TelemetryRedaction.Redact(context.Request.Path.Value));
            result = Results.Problem(
                title: "Something went wrong",
                detail: "The server hit an unexpected error. It has been reported; try again in a moment.",
                statusCode: StatusCodes.Status500InternalServerError,
                extensions: new Dictionary<string, object?> { ["traceId"] = context.TraceIdentifier });
        }

        await result.ExecuteAsync(context).ConfigureAwait(false);
        return true;
    }

    private static PostgresException? FindPostgres(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                return postgres;
            }
        }

        return null;
    }
}
