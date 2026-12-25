using DocuMind.Domain.Common;

namespace DocuMind.Domain.Entities;

public enum ChatRole { User, Assistant }

public sealed class ChatMessage : BaseEntity
{
    public ChatMessage(Guid sessionId, ChatRole role, string content, string citationsJson = "[]")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        if (sessionId == Guid.Empty || !Enum.IsDefined(role))
            throw new DomainException("Invalid chat message metadata.");
        SessionId = sessionId;
        Role = role;
        Content = content;
        CitationsJson = citationsJson;
    }

    public Guid SessionId { get; private set; }
    public ChatRole Role { get; private set; }
    public string Content { get; private set; }
    public string CitationsJson { get; private set; }
    public DateTime CreatedAtUtc { get; private set; } = DateTime.UtcNow;
}
