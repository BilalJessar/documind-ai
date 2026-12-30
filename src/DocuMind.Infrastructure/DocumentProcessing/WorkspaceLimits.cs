namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class WorkspaceLimits
{
    public int MaxDocuments { get; init; } = 200;
    public long MaxStorageBytes { get; init; } = 100 * 1024 * 1024;
    public int MaxRecoveryRetries { get; init; } = 3;
}
