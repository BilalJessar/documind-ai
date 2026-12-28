using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using DocuMind.Domain.Entities;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.API.Controllers;

public sealed record NameRequest([Required, StringLength(80)] string Name);

[ApiController]
[Route("api/v1")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DeveloperController(ApplicationDbContext db, DeveloperAccess access) : ControllerBase
{
    [AllowAnonymous]
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("signup")]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> Signup(NameRequest request, [FromServices] IHostEnvironment environment,
        CancellationToken token)
    {
        if (!access.Enabled || access.DailySignups <= 0 || access.DailySignupsPerAddress <= 0) return NotFound();
        if (Request.Headers["X-DocuMind-Signup"] != "create" || request.Name.Any(char.IsControl))
            return BadRequest();

        // The production listener is loopback-only. Nginx overwrites X-Real-IP.
        var client = HttpContext.Connection.RemoteIpAddress ?? IPAddress.Loopback;
        if (environment.IsProduction())
        {
            if (!IPAddress.TryParse(Request.Headers["X-Real-IP"].ToString(), out var forwarded)) return BadRequest();
            client = forwarded;
        }
        var now = DateTime.UtcNow;
        var day = DateOnly.FromDateTime(now);
        var address = client.MapToIPv6().GetAddressBytes();
        if (!client.MapToIPv6().IsIPv4MappedToIPv6) Array.Clear(address, 8, 8);
        var hash = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(access.AdminToken),
            Encoding.UTF8.GetBytes($"signup/{day:yyyyMMdd}/{Convert.ToHexString(address)}")));

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // Serialize only new registrations across replicas so parallel attempts
        // cannot exceed either quota. Quotas and provisioning commit together.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714301)", token);
        await db.SignupCounts.Where(c => c.Day < day).ExecuteDeleteAsync(token);
        var counts = await db.SignupCounts.Where(c => c.Day == day).ToListAsync(token);
        var current = counts.SingleOrDefault(c => c.ClientHash == hash);
        if (counts.Sum(c => c.Count) >= access.DailySignups || current?.Count >= access.DailySignupsPerAddress)
        {
            Response.Headers.RetryAfter = Math.Ceiling((now.Date.AddDays(1) - now).TotalSeconds).ToString("0");
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }
        if (current == null) db.SignupCounts.Add(new SignupCount { Day = day, ClientHash = hash, Count = 1 });
        else current.Count++;
        var result = await CreateWorkspace(request, token);
        await transaction.CommitAsync(token);
        return result;
    }

    [Authorize(Roles = DeveloperAccess.Admin)]
    [HttpPost("developers")]
    public Task<IActionResult> Provision(NameRequest request, CancellationToken token) =>
        CreateWorkspace(request, token);

    private async Task<IActionResult> CreateWorkspace(NameRequest request, CancellationToken token)
    {
        var secret = DeveloperAccess.Issue("dm_owner_");
        var developer = new Developer { Name = request.Name.Trim(), OwnerTokenHash = DeveloperAccess.Hash(secret) };
        db.Developers.Add(developer);
        await db.SaveChangesAsync(token);
        return StatusCode(201, new { developer.Id, developer.Name, ownerToken = secret });
    }

    [Authorize(Roles = DeveloperAccess.Owner)]
    [HttpGet("keys")]
    public async Task<IActionResult> Keys(CancellationToken token) =>
        Ok(await db.DeveloperKeys.Where(k => k.DeveloperId == db.TenantId)
            .OrderByDescending(k => k.CreatedAtUtc)
            .Select(k => new { k.Id, k.Name, k.CreatedAtUtc, k.RevokedAtUtc }).ToListAsync(token));

    [Authorize(Roles = DeveloperAccess.Owner)]
    [HttpPost("keys")]
    public async Task<IActionResult> CreateKey(NameRequest request, CancellationToken token)
    {
        var secret = DeveloperAccess.Issue("dm_key_");
        var key = new DeveloperKey
        {
            DeveloperId = db.TenantId, Name = request.Name.Trim(), TokenHash = DeveloperAccess.Hash(secret)
        };
        db.DeveloperKeys.Add(key);
        await db.SaveChangesAsync(token);
        return StatusCode(201, new { key.Id, key.Name, key.CreatedAtUtc, apiKey = secret });
    }

    [Authorize(Roles = DeveloperAccess.Owner)]
    [HttpDelete("keys/{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken token)
    {
        var now = DateTime.UtcNow;
        var count = await db.DeveloperKeys
            .Where(k => k.DeveloperId == db.TenantId && k.Id == id && k.RevokedAtUtc == null)
            .ExecuteUpdateAsync(set => set.SetProperty(k => k.RevokedAtUtc, now), token);
        return count == 0 ? NotFound() : NoContent();
    }

    [Authorize(Roles = DeveloperAccess.Owner)]
    [HttpGet("usage")]
    public async Task<IActionResult> Usage(CancellationToken token)
    {
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        var usage = await db.Developers.Where(d => d.Id == db.TenantId).Select(d => new
        {
            d.Id, d.Name, day, access.DailyLimit,
            requests = db.DailyUsages.Where(u => u.DeveloperId == d.Id && u.Day == day)
                .Select(u => u.Requests).FirstOrDefault()
        }).SingleAsync(token);
        return Ok(usage);
    }
}
