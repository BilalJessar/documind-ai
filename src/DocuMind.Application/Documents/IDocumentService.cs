using DocuMind.Domain.Enums;

namespace DocuMind.Application.Documents;

public sealed record DocumentInfo(Guid Id, string FileName, string ContentType, long FileSizeBytes,
    DocumentStatus Status, int TotalChunks, DateTime CreatedAtUtc, DateTime? ProcessedAtUtc, string? ErrorMessage);
public sealed record DocumentPage(int Page, int PageSize, int Total, IReadOnlyList<DocumentInfo> Items);
public enum UploadStatus { Accepted, Invalid, TooLarge, Duplicate, WorkspaceFull }
public sealed record UploadResult(UploadStatus Status, DocumentInfo? Document = null, string? Error = null);
public enum ReprocessStatus { Accepted, NotFound, NotFailed, MissingSource }

public interface IDocumentService
{
    const long MaxBytes = 25 * 1024 * 1024;
    Task<UploadResult> UploadAsync(string fileName, string contentType, Stream content, CancellationToken token);
    Task<DocumentPage> ListAsync(int page, int pageSize, CancellationToken token);
    Task<DocumentInfo?> FindAsync(Guid id, CancellationToken token);
    Task<ReprocessStatus> ReprocessAsync(Guid id, CancellationToken token);
    Task<bool> DeleteAsync(Guid id, CancellationToken token);
}
