using System.Linq.Expressions;
using System.Security.Cryptography;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Documents;
using DocuMind.Domain.Entities;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class DocumentService(ApplicationDbContext db, DocumentStorage storage, IIngestionQueue queue)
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
        var existing = await ByHash(hash, token);
        if (existing is not null) return new(UploadStatus.Duplicate, existing);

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
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
               { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_documents_tenant_id_file_hash_sha256" })
        {
            // Concurrent uploads can both pass the pre-check.
            File.Delete(path);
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
