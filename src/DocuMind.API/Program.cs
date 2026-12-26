using System.Diagnostics;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using DocuMind.API;
using DocuMind.API.Middleware;
using DocuMind.Infrastructure;
using DocuMind.Infrastructure.AI;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers().AddJsonOptions(options =>
    options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("chat", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        }));
    options.OnRejected = async (context, token) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait))
            context.HttpContext.Response.Headers.RetryAfter = Math.Ceiling(wait.TotalSeconds).ToString("0");
        await Results.Problem(statusCode: 429, title: "Chat limit reached. Try again shortly.")
            .ExecuteAsync(context.HttpContext);
    };
});
builder.Services.AddPersistence(builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Set ConnectionStrings__DefaultConnection to the PostgreSQL connection string."));
builder.Services.AddDocumentAI(builder.Configuration.GetSection("AIProvider").Get<AiOptions>() ?? new(),
    builder.Configuration["StorageRoot"] ?? Path.Combine(builder.Environment.ContentRootPath, ".local", "uploads"));
builder.Services.AddRuntimeServices(builder.Configuration.GetConnectionString("Redis") ?? "127.0.0.1:56379");

var app = builder.Build();
if (app.Configuration.GetValue<bool>("Database:ApplyMigrations"))
{
    // The single local Compose API owns schema startup before its worker begins.
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await db.Database.MigrateAsync();
}

app.Use(async (context, next) =>
{
    var started = Stopwatch.GetTimestamp();
    context.Response.Headers["X-Correlation-ID"] = context.TraceIdentifier;
    try { await next(context); }
    finally
    {
        if (context.Request.Path.StartsWithSegments("/api"))
            app.Logger.LogInformation("{TraceId} {Method} {Path} returned {Status} in {Elapsed} ms",
                context.TraceIdentifier, context.Request.Method, context.Request.Path,
                context.Response.StatusCode, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }
});
app.UseExceptionHandler();
app.UseStatusCodePages();
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
    app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
}
app.UseRouting();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    // Reject known oversized bodies before MVC converts a form-read failure into HTTP 400.
    var limit = context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize;
    if (context.Request.ContentLength > limit)
    {
        await Results.Problem(statusCode: 413, title: "The upload exceeds the request limit.")
            .ExecuteAsync(context);
        return;
    }
    await next(context);
});
app.MapHealthChecks("/health", new HealthCheckOptions
{
    ResponseWriter = (context, report) => context.Response.WriteAsJsonAsync(new
    {
        status = report.Status.ToString(),
        checks = report.Entries.ToDictionary(e => e.Key, e => e.Value.Status.ToString())
    })
});
app.MapControllers();
app.Run();

public partial class Program { }
