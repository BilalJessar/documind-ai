using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocuMind.API;

public sealed class DeveloperAccess
{
    public bool Enabled { get; init; }
    public string AdminToken { get; init; } = "";
    public int DailyLimit { get; init; } = 1000;
    public int DailySignups { get; init; } = 10;
    public int DailySignupsPerAddress { get; init; } = 2;

    public const string Admin = "operator";
    public const string Owner = "owner";
    public const string Application = "application";

    public static string Issue(string prefix) => prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

public sealed class WorkspaceAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    DeveloperAccess access, ApplicationDbContext db) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!access.Enabled)
            return Request.Headers.ContainsKey("Authorization")
                ? AuthenticateResult.Fail("Developer access is disabled.")
                : Ticket(DeveloperAccess.Application);

        if (!Request.Headers.ContainsKey("Authorization"))
        {
            var session = await BrowserSessions.FindAsync(Request, db);
            if (session == null) return AuthenticateResult.NoResult();
            // Rotation and revocation invalidate all related browser sessions immediately.
            var valid = session.Role == DeveloperAccess.Owner
                ? await db.Developers.AnyAsync(d => d.Id == session.DeveloperId &&
                    d.OwnerTokenHash == session.CredentialHash, Context.RequestAborted)
                : await db.DeveloperKeys.AnyAsync(k => k.DeveloperId == session.DeveloperId &&
                    k.TokenHash == session.CredentialHash && k.RevokedAtUtc == null, Context.RequestAborted);
            if (!valid) return AuthenticateResult.Fail("Credential no longer valid.");
            db.BindTenant(session.DeveloperId);
            return Ticket(session.Role);
        }

        if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out var header) ||
            !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            header.Parameter is not { Length: > 0 and <= 256 } token)
            return AuthenticateResult.Fail("Invalid authorization header.");

        var hash = DeveloperAccess.Hash(token);
        if (CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(hash),
                Encoding.UTF8.GetBytes(DeveloperAccess.Hash(access.AdminToken))))
            return Ticket(DeveloperAccess.Admin);

        var owner = token.StartsWith("dm_owner_", StringComparison.Ordinal);
        Guid? tenantId = null;
        if (owner)
            tenantId = await db.Developers.Where(d => d.OwnerTokenHash == hash)
                .Select(d => (Guid?)d.Id).SingleOrDefaultAsync(Context.RequestAborted);
        else if (token.StartsWith("dm_key_", StringComparison.Ordinal))
            tenantId = await db.DeveloperKeys.Where(k => k.TokenHash == hash && k.RevokedAtUtc == null)
                .Select(k => (Guid?)k.DeveloperId).SingleOrDefaultAsync(Context.RequestAborted);

        if (tenantId is null) return AuthenticateResult.Fail("Invalid credential.");
        db.BindTenant(tenantId.Value);
        return Ticket(owner ? DeveloperAccess.Owner : DeveloperAccess.Application);
    }

    private AuthenticateResult Ticket(string role)
    {
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Role, role),
            new Claim(ClaimTypes.NameIdentifier, db.TenantId.ToString())], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return base.HandleChallengeAsync(properties);
    }
}
