using System.Diagnostics;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using DocuMind.API;
using DocuMind.API.Middleware;
using DocuMind.Infrastructure;
using DocuMind.Infrastructure.AI;
using DocuMind.Infrastructure.DocumentProcessing;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.OpenApi.Models;

if (args is ["--check-migrations", .. var applied])
{
    using var review = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseNpgsql("Host=127.0.0.1", options => options.UseVector()).Options);
    Console.WriteLine(MigrationReview.CanDeploy(review.GetService<IMigrationsAssembly>(), applied)
        ? "additive" : "review_required");
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers().AddJsonOptions(options =>
    options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
var access = builder.Configuration.GetSection("DeveloperAccess").Get<DeveloperAccess>() ?? new();
if (access.Enabled && (access.AdminToken.Trim().Length is < 32 or > 256 ||
    access.AdminToken.Any(char.IsWhiteSpace) || access.DailyLimit < 1))
    throw new InvalidOperationException("Configure a random DeveloperAccess admin token (32-256 characters) and a positive daily limit.");
builder.Services.AddSingleton(access);
var limits = builder.Configuration.GetSection("WorkspaceLimits").Get<WorkspaceLimits>() ?? new();
if (limits.MaxDocuments < 1 || limits.MaxStorageBytes < 1 || limits.MaxRecoveryRetries < 0)
    throw new InvalidOperationException("WorkspaceLimits requires positive document and storage limits and non-negative recovery retries.");
builder.Services.AddSingleton(limits);
builder.Services.AddAuthentication("Workspace")
    .AddScheme<AuthenticationSchemeOptions, WorkspaceAuthentication>("Workspace", _ => { });
builder.Services.AddAuthorization();
builder.Services.AddSwaggerGen(options =>
{
    if (!access.Enabled) return;
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http, Scheme = "bearer",
        Description = "Use an application key for documents and chat, or an owner token for key management."
    });
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme { Reference = new OpenApiReference
            { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }] = Array.Empty<string>()
    });
});
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("chat", context => RateLimitPartition.GetFixedWindowLimiter(
        access.Enabled ? context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value
            : context.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new FixedWindowRateLimiterOptions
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
if (builder.Configuration.GetValue<bool>("Ocr:Enabled"))
    builder.Services.AddSingleton<IPdfPageOcr>(new TesseractPageOcr(builder.Configuration["Ocr:Languages"] ?? "eng"));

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
if (access.Enabled)
{
    app.MapBrowserSessions();
    app.MapGet("/developer", () => Results.Redirect("/developer/index.html")).ExcludeFromDescription();
    var files = new StaticFileOptions
    {
        OnPrepareResponse = file =>
        {
            var headers = file.Context.Response.Headers;
            headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            if (file.Context.Request.Path.StartsWithSegments("/swagger"))
                headers.ContentSecurityPolicy += "; style-src 'self' 'unsafe-inline'; img-src 'self' data:";
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "no-store";
        }
    };
    app.UseStaticFiles(files);
    app.MapFallbackToFile("/app/{*path:nonfile}", "app/index.html", files);
}
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    if (access.Enabled)
        app.UseSwaggerUI(options =>
        {
            options.RoutePrefix = "swagger/full";
            options.SwaggerEndpoint("/swagger/v1/swagger.json", "DocuMind API");
        });
    app.UseSwaggerUI();
    app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
}
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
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
if (access.Enabled) app.UseMiddleware<DailyQuotaMiddleware>();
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
