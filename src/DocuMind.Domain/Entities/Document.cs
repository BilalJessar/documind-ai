using DocuMind.Domain.Common;
using DocuMind.Domain.Enums;

namespace DocuMind.Domain.Entities;

public sealed class Document : BaseEntity
{
    public Document(string fileName, string contentType, long fileSizeBytes, string fileHashSha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        if (fileName.Length > 255 || contentType.Length > 100 || fileSizeBytes <= 0)
            throw new DomainException("Invalid file metadata.");
        if (fileHashSha256 is not { Length: 64 } || !fileHashSha256.All(Uri.IsHexDigit))
            throw new DomainException("Expected a SHA-256 hash in hexadecimal format.");

        FileName = fileName;
        ContentType = contentType;
        FileSizeBytes = fileSizeBytes;
        FileHashSha256 = fileHashSha256.ToLowerInvariant();
    }

    public Guid TenantId { get; init; }
    public string FileName { get; private set; }
    public string ContentType { get; private set; }
    public long FileSizeBytes { get; private set; }
    public string FileHashSha256 { get; private set; }
    public DocumentStatus Status { get; private set; } = DocumentStatus.Pending;
    // Null is the original attempt, including rows created before retry tracking.
    public int? RecoveryRetries { get; private set; }
    public string? ErrorMessage { get; private set; }
    public int TotalChunks { get; private set; }
    public DateTime CreatedAtUtc { get; private set; } = DateTime.UtcNow;
    public DateTime? ProcessedAtUtc { get; private set; }

    public void MarkAsProcessing()
    {
        RequireStatus(DocumentStatus.Pending);
        Status = DocumentStatus.Processing;
    }

    public void Requeue()
    {
        RequireStatus(DocumentStatus.Failed);
        Status = DocumentStatus.Pending;
        RecoveryRetries = null;
        ErrorMessage = null;
        ProcessedAtUtc = null;
        TotalChunks = 0;
    }

    public void MarkAsCompleted(int chunkCount)
    {
        RequireStatus(DocumentStatus.Processing);
        if (chunkCount <= 0) throw new DomainException("A completed document needs at least one chunk.");
        TotalChunks = chunkCount;
        ProcessedAtUtc = DateTime.UtcNow;
        Status = DocumentStatus.Completed;
    }

    public void MarkAsFailed(string error)
    {
        RequireStatus(DocumentStatus.Processing);
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        ErrorMessage = error;
        ProcessedAtUtc = DateTime.UtcNow;
        Status = DocumentStatus.Failed;
    }

    private void RequireStatus(DocumentStatus expected)
    {
        if (Status != expected)
            throw new DomainException($"Expected document status {expected}, found {Status}.");
    }
}
