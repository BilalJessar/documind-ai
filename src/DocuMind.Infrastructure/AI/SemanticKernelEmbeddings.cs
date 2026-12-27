using DocuMind.Domain.Entities;
using Microsoft.Extensions.AI;

namespace DocuMind.Infrastructure.AI;

public sealed class SemanticKernelEmbeddings(IEmbeddingGenerator<string, Embedding<float>> generator, AiOptions options)
    : Application.Abstractions.IEmbeddingGenerator
{
    public async Task<IReadOnlyList<float[]>> GenerateAsync(IReadOnlyList<string> texts,
        CancellationToken cancellationToken)
    {
        // Bound work per HTTP request on CPU-limited hosts without changing chunk order.
        var result = new List<float[]>(texts.Count);
        foreach (var batch in texts.Chunk(options.EmbeddingBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var embeddings = await generator.GenerateAsync(batch, cancellationToken: cancellationToken);
            if (embeddings.Count != batch.Length || embeddings.Any(e => e.Vector.Length != DocumentChunk.Dimensions))
                throw new InvalidDataException("Expected one 768-dimensional embedding per input.");
            result.AddRange(embeddings.Select(e => e.Vector.ToArray()));
        }
        return result;
    }
}
