using System.ClientModel;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.SemanticKernel;
using Npgsql;

namespace DocuMind.API.Middleware;

public sealed class ApiExceptionHandler(IProblemDetailsService problems) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception,
        CancellationToken cancellationToken)
    {
        var (status, title) = exception switch
        {
            BadHttpRequestException bad => (bad.StatusCode, "The request could not be read."),
            DbUpdateConcurrencyException => (409, "Document changed during the request."),
            NpgsqlException or DbUpdateException => (503, "Database unavailable."),
            OperationCanceledException or TimeoutException => (504, "The service timed out."),
            HttpRequestException or HttpOperationException or ClientResultException or InvalidDataException =>
                (502, "The upstream service could not complete the request."),
            _ => (500, "The request could not be completed.")
        };
        context.Response.StatusCode = status;
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new ProblemDetails
            {
                Status = status, Title = title, Instance = context.Request.Path,
                Extensions = { ["traceId"] = context.TraceIdentifier }
            }
        });
    }
}
