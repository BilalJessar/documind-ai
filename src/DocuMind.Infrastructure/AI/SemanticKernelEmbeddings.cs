using DocuMind.Domain.Entities;
using Microsoft.Extensions.AI;

namespace DocuMind.Infrastructure.AI;

public sealed class SemanticKernelEmbeddings(IEmbeddingGenerator<string, Embedding<float>> generator)
    : Application.Abstractions.IEmbeddingGenerator
{
    public async Task<IReadOnlyList<float[]>> GenerateAsync(IReadOnlyList<string> texts,
        CancellationToken cancellationToken)
    {
        var embeddings = await generator.GenerateAsync(texts, cancellationToken: cancellationToken);
        if (embeddings.Count != texts.Count || embeddings.Any(e => e.Vector.Length != DocumentChunk.Dimensions))
            throw new InvalidDataException("Expected one 768-dimensional embedding per input.");
        return embeddings.Select(e => e.Vector.ToArray()).ToArray();
    }
}
