namespace DocuMind.Application.Abstractions;

public sealed record TextPage(int PageNumber, string Text);

public interface ITextExtractor
{
    string ContentType { get; }
    IEnumerable<TextPage> Extract(Stream input, CancellationToken cancellationToken = default);
}
