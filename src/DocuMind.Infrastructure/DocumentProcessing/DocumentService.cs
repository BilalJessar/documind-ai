using System.Linq.Expressions;
using System.Security.Cryptography;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Documents;
using DocuMind.Domain.Entities;
using DocuMind.Domain.Enums;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class DocumentService(ApplicationDbContext db, DocumentStorage storage, IIngestionQueue queue,
    WorkspaceLimits limits)
    : IDocumentService
{
    private static readonly Expression<Func<Document, DocumentInfo>> Project = d =>
        new(d.Id, d.FileName, d.ContentType, d.FileSizeBytes, d.Status, d.TotalChunks,
            d.CreatedAtUtc, d.ProcessedAtUtc, d.ErrorMessage);

    public async Task<UploadResult> UploadAsync(string fileName, string contentType, Stream content,
        CancellationToken token)
    {
        if (content.Length > IDocumentService.MaxBytes) return new(UploadStatus.TooLarge);
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        var mime = UploadValidator.Detect(name, contentType, content);
        if (mime is null)
            return new(UploadStatus.Invalid, Error: "Choose a non-empty PDF, DOCX or text file matching its extension.");

        var hash = Convert.ToHexString(await SHA256.HashDataAsync(content, token)).ToLowerInvariant();
        // Serialize admission per workspace. Read usage after acquiring the lock so the
        // next upload sees the previous commit, even when it uses another API key.
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(714302, hashtext({db.TenantId}::text))", token);
        var existing = await ByHash(hash, token);
        if (existing is not null) return new(UploadStatus.Duplicate, existing);

        // The tenant filter scopes both totals. Failed uploads still retain their originals.
        var usage = await db.Documents.GroupBy(d => d.TenantId)
            .Select(g => new { Count = g.Count(), Bytes = g.Sum(d => d.FileSizeBytes) })
            .SingleOrDefaultAsync(token);
        if (usage?.Count >= limits.MaxDocuments)
            return new(UploadStatus.WorkspaceFull, Error: "Workspace document limit reached.");
        if (content.Length > limits.MaxStorageBytes - (usage?.Bytes ?? 0))
            return new(UploadStatus.WorkspaceFull, Error: "Workspace storage limit exceeded.");

        var document = new Document(name, mime, content.Length, hash) { TenantId = db.TenantId };
        var path = storage.PathFor(document.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        content.Position = 0;
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                         81920, FileOptions.Asynchronous))
        {
            try { await content.CopyToAsync(output, token); }
            catch
            {
                await output.DisposeAsync();
                File.Delete(path);
                throw;
            }
        }

        try
        {
            db.Documents.Add(document);
            await db.SaveChangesAsync(token);
            // Never wait for the bounded queue while holding the workspace lock.
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
               { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_documents_tenant_id_file_hash_sha256" })
        {
            File.Delete(path);
            await transaction.RollbackAsync(CancellationToken.None);
            return new(UploadStatus.Duplicate, await ByHash(hash, token));
        }
        catch
        {
            File.Delete(path);
            throw;
        }

        try
        {
            await queue.EnqueueAsync(document.Id, token);
        }
        catch
        {
            await db.Documents.Where(d => d.Id == document.Id).ExecuteDeleteAsync(CancellationToken.None);
            File.Delete(path);
            throw;
        }
        return new(UploadStatus.Accepted, new DocumentInfo(document.Id, name, mime, content.Length,
            document.Status, 0, document.CreatedAtUtc, null, null));
    }

    private Task<DocumentInfo?> ByHash(string hash, CancellationToken token) =>
        db.Documents.Where(d => d.FileHashSha256 == hash).Select(Project).SingleOrDefaultAsync(token);

    public Task<DocumentInfo?> FindAsync(Guid id, CancellationToken token) =>
        db.Documents.Where(d => d.Id == id).Select(Project).SingleOrDefaultAsync(token);

    public async Task<ReprocessStatus> ReprocessAsync(Guid id, CancellationToken token)
    {
        // The workspace filter also applies to the initial lookup and queue compensation.
        var document = await db.Documents.SingleOrDefaultAsync(d => d.Id == id, token);
        if (document is null) return ReprocessStatus.NotFound;
        if (document.Status != DocumentStatus.Failed) return ReprocessStatus.NotFailed;
        if (!File.Exists(storage.PathFor(id))) return ReprocessStatus.MissingSource;

        var error = document.ErrorMessage;
        var processed = document.ProcessedAtUtc;
        var retries = document.RecoveryRetries;
        document.Requeue();
        try
        {
            // Status is an EF concurrency token. Only one caller can claim the failure.
            await db.SaveChangesAsync(token);
        }
        catch (DbUpdateConcurrencyException)
        {
            return await db.Documents.AnyAsync(d => d.Id == id, token)
                ? ReprocessStatus.NotFailed : ReprocessStatus.NotFound;
        }

        try { await queue.EnqueueAsync(id, token); }
        catch
        {
            await db.Documents.Where(d => d.Id == id && d.Status == DocumentStatus.Pending)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(d => d.Status, DocumentStatus.Failed)
                    .SetProperty(d => d.RecoveryRetries, retries)
                    .SetProperty(d => d.ProcessedAtUtc, processed)
                    .SetProperty(d => d.ErrorMessage, error), CancellationToken.None);
            throw;
        }
        return ReprocessStatus.Accepted;
    }

    public async Task<DocumentPage> ListAsync(int page, int pageSize, CancellationToken token)
    {
        var total = await db.Documents.CountAsync(token);
        var items = await db.Documents.OrderByDescending(d => d.CreatedAtUtc).ThenBy(d => d.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).Select(Project).ToArrayAsync(token);
        return new DocumentPage(page, pageSize, total, items);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var count = await db.Documents.Where(d => d.Id == id).ExecuteDeleteAsync(token);
        if (count == 0) return false;
        File.Delete(storage.PathFor(id));
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }
}
