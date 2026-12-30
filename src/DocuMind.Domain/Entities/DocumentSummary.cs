namespace DocuMind.Domain.Entities;

// A pending row doubles as a durable work item. Only the final digest is published.
public sealed class DocumentSummary
{
    public Guid DocumentId { get; init; }
    public string? Content { get; set; }
    public DateTime? NextAttemptUtc { get; set; } = DateTime.UtcNow;
    public int Attempts { get; set; }
}
