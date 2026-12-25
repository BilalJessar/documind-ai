using System.Collections.Concurrent;
using DocuMind.Application.Abstractions;
using DocuMind.Domain.Entities;

namespace DocuMind.IntegrationTests;

public sealed class BatchRecorder
{
    public ConcurrentQueue<int> Sizes { get; } = new();
}

internal sealed class TestEmbeddings(BatchRecorder recorder) : IEmbeddingGenerator
{
    public Task<IReadOnlyList<float[]>> GenerateAsync(
        IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        recorder.Sizes.Enqueue(texts.Count);
        if (texts.Any(text => text == "fail")) throw new InvalidDataException("Test batch rejected.");
        var vectors = texts.Select(_ =>
        {
            var vector = new float[DocumentChunk.Dimensions];
            vector[0] = 1;
            return vector;
        }).ToArray();
        return Task.FromResult<IReadOnlyList<float[]>>(vectors);
    }
}
