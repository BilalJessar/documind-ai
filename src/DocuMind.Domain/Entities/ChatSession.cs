using DocuMind.Domain.Common;

namespace DocuMind.Domain.Entities;

public sealed class ChatSession : BaseEntity
{
    public ChatSession(string title, Guid? documentId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (title.Length > 200) throw new DomainException("Title exceeds 200 characters.");
        Title = title;
        DocumentId = documentId;
    }

    public string Title { get; private set; }
    public Guid? DocumentId { get; private set; }
    public DateTime CreatedAtUtc { get; private set; } = DateTime.UtcNow;
}
