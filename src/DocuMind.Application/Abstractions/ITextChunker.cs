namespace DocuMind.Application.Abstractions;

public sealed record TextChunk(int PageNumber, string Content, int TokenCount);

public interface ITextChunker
{
    IEnumerable<TextChunk> Split(TextPage page);
}
