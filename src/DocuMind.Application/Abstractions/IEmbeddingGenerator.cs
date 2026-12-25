namespace DocuMind.Application.Abstractions;

public interface IEmbeddingGenerator
{
    Task<IReadOnlyList<float[]>> GenerateAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken);
}
