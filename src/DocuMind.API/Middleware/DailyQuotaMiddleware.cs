using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.API.Middleware;

public sealed class DailyQuotaMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ApplicationDbContext db, DeveloperAccess access)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is null ||
            !context.User.IsInRole(DeveloperAccess.Application))
        {
            await next(context);
            return;
        }

        var now = DateTime.UtcNow;
        var day = DateOnly.FromDateTime(now);
        var limit = access.DailyLimit;
        // Count admission once, including cache hits and streams. PostgreSQL serializes concurrent
        // increments of the workspace/day row, including requests handled by other API instances.
        var admitted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO daily_usage (developer_id, day, requests)
            VALUES ({db.TenantId}, {day}, 1)
            ON CONFLICT (developer_id, day) DO UPDATE SET requests = daily_usage.requests + 1
            WHERE daily_usage.requests < {limit}
            """, context.RequestAborted);
        if (admitted == 0)
        {
            context.Response.Headers.RetryAfter = Math.Ceiling((now.Date.AddDays(1) - now).TotalSeconds).ToString("0");
            await Results.Problem(statusCode: 429, title: "Daily workspace quota reached. Resets at midnight UTC.")
                .ExecuteAsync(context);
            return;
        }
        await next(context);
    }
}
