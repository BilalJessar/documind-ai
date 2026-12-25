namespace DocuMind.Application.Abstractions;

public sealed record CitationDto(Guid DocumentId, string FileName, int PageNumber, string Snippet,
    double SimilarityScore);

public sealed record ChatResponseDto(string Answer, IReadOnlyList<CitationDto> Citations)
{
    public string AnswerSource => Citations.Count == 0 ? "general_ai" : "document";
}

public sealed record StreamChunkDto(string Text, IReadOnlyList<CitationDto>? Citations = null,
    string AnswerSource = "document");

public interface IRagService
{
    Task<ChatResponseDto> AskAsync(string question, Guid? documentId, CancellationToken cancellationToken);
    IAsyncEnumerable<StreamChunkDto> StreamAsync(string question, Guid? documentId,
        CancellationToken cancellationToken);
}

public interface IVectorStore
{
    Task<IReadOnlyList<CitationDto>> GetOverviewAsync(float[] vector, Guid documentId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<CitationDto>> SearchAsync(float[] vector, string question, Guid? documentId,
        CancellationToken cancellationToken);
}
