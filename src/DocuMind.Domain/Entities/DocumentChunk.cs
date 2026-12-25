using DocuMind.Domain.Common;

namespace DocuMind.Domain.Entities;

public sealed class DocumentChunk : BaseEntity
{
    public const int Dimensions = 768;

    public DocumentChunk(Guid documentId, int chunkIndex, int pageNumber, string content,
        int tokenCount, float[] embedding)
    {
        if (documentId == Guid.Empty || chunkIndex < 0 || pageNumber < 1 || tokenCount < 1)
            throw new DomainException("Invalid document chunk metadata.");
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        if (embedding is not { Length: Dimensions } || !embedding.All(float.IsFinite)
            || embedding.All(value => value == 0))
            throw new DomainException("Expected a nonzero vector with 768 finite values.");

        DocumentId = documentId;
        ChunkIndex = chunkIndex;
        PageNumber = pageNumber;
        Content = content;
        TokenCount = tokenCount;
        Embedding = embedding;
    }

    public Guid DocumentId { get; private set; }
    public int ChunkIndex { get; private set; }
    public int PageNumber { get; private set; }
    public string Content { get; private set; }
    public int TokenCount { get; private set; }
    public float[] Embedding { get; private set; }
}
