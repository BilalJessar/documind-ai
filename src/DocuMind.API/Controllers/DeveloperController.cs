using System.ComponentModel.DataAnnotations;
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
    [Authorize(Roles = DeveloperAccess.Admin)]
    [HttpPost("developers")]
    public async Task<IActionResult> Provision(NameRequest request, CancellationToken token)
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
