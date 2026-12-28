using DocuMind.Domain.Entities;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.API;

internal static class BrowserSessions
{
    private const string Header = "X-DocuMind-Session";
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(365);

    // Never use ambient cookies alone. Browser clients opt in with a non-simple
    // header, and the application does not grant cross-origin access.
    public static string? Role(HttpRequest request) => request.Headers[Header].ToString() switch
    {
        DeveloperAccess.Owner => DeveloperAccess.Owner,
        DeveloperAccess.Application => DeveloperAccess.Application,
        _ => null
    };

    private static bool Secure(HttpRequest request) =>
        request.IsHttps || !request.HttpContext.RequestServices.GetRequiredService<IHostEnvironment>().IsDevelopment()
        || request.Host.Host is not ("localhost" or "127.0.0.1" or "[::1]");

    private static string Name(HttpRequest request, string role) =>
        (Secure(request) ? "__Host-" : "") + "dm_" + role;

    private static CookieOptions Options(HttpRequest request) => new()
    {
        Path = "/", HttpOnly = true, Secure = Secure(request), SameSite = SameSiteMode.Strict,
        MaxAge = Lifetime, IsEssential = true
    };

    public static async Task<BrowserSession?> FindAsync(HttpRequest request, ApplicationDbContext db)
    {
        if (Role(request) is not { } role ||
            request.Cookies[Name(request, role)] is not { Length: 64 } id) return null;
        var hash = DeveloperAccess.Hash(id);
        return await db.BrowserSessions.SingleOrDefaultAsync(s =>
            s.IdHash == hash && s.Role == role && s.ExpiresAtUtc > DateTime.UtcNow,
            request.HttpContext.RequestAborted);
    }

    public static void MapBrowserSessions(this WebApplication app)
    {
        app.MapMethods("/api/v1/session/{role}", ["GET", "POST", "DELETE"], HandleAsync)
            .ExcludeFromDescription();
    }

    private static async Task<IResult> HandleAsync(string role, HttpContext context, ApplicationDbContext db,
        CancellationToken token)
    {
        var request = context.Request;
        context.Response.Headers.CacheControl = "no-store";
        if (Role(request) != role) return Results.BadRequest();
        var name = Name(request, role);
        var options = Options(request);
        var prior = await FindAsync(request, db);

        if (HttpMethods.IsDelete(request.Method))
        {
            if (prior != null)
                await db.BrowserSessions.Where(s => s.IdHash == prior.IdHash).ExecuteDeleteAsync(token);
            options.MaxAge = null;
            context.Response.Cookies.Delete(name, options);
            return Results.NoContent();
        }

        if (!context.User.IsInRole(role)) return Results.Unauthorized();
        var now = DateTime.UtcNow;
        if (HttpMethods.IsPost(request.Method))
        {
            // Only a freshly validated bearer credential can establish a new session.
            if (!request.Headers.ContainsKey("Authorization")) return Results.Unauthorized();
            var id = DeveloperAccess.Issue("");
            var credential = System.Net.Http.Headers.AuthenticationHeaderValue.Parse(request.Headers.Authorization.ToString());
            await db.BrowserSessions.Where(s => s.ExpiresAtUtc <= now).ExecuteDeleteAsync(token);
            if (prior != null) db.BrowserSessions.Remove(prior);
            db.BrowserSessions.Add(new BrowserSession
            {
                IdHash = DeveloperAccess.Hash(id), DeveloperId = db.TenantId, Role = role,
                CredentialHash = DeveloperAccess.Hash(credential.Parameter!), ExpiresAtUtc = now + Lifetime
            });
            await db.SaveChangesAsync(token);
            context.Response.Cookies.Append(name, id, options);
        }
        else if (prior != null && !request.Headers.ContainsKey("Authorization") &&
                 prior.ExpiresAtUtc < now + Lifetime - TimeSpan.FromDays(1))
        {
            prior.ExpiresAtUtc = now + Lifetime;
            await db.SaveChangesAsync(token);
            context.Response.Cookies.Append(name, request.Cookies[name]!, options);
        }
        return Results.NoContent();
    }
}
