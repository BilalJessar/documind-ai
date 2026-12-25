using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.DocumentProcessing;
using Microsoft.ML.Tokenizers;

namespace DocuMind.UnitTests;

public class ChunkerTests
{
    private readonly RecursiveTokenChunker _chunker = new();

    [Fact]
    public void Handles_empty_and_short_pages()
    {
        Assert.Empty(_chunker.Split(new TextPage(1, " \n\t")));
        var single = Assert.Single(_chunker.Split(new TextPage(2, "A single line")));
        Assert.Equal(2, single.PageNumber);
        Assert.Equal("A single line", single.Content);
    }

    [Theory]
    [InlineData(" policy")]
    [InlineData("معاہدہ📄")]
    [InlineData("wordwithoutspaces")]
    [InlineData("A clause ends here. Another paragraph.\n\n")]
    public void Preserves_text_and_overlaps_without_crossing_pages(string phrase)
    {
        var tokenizer = TiktokenTokenizer.CreateForEncoding("cl100k_base");
        var input = string.Concat(Enumerable.Repeat(phrase, 1300)).Trim();
        var chunks = _chunker.Split(new TextPage(7, input)).ToArray();
        Assert.True(chunks.Length > 1);
        var rebuilt = chunks[0].Content;
        for (var i = 0; i < chunks.Length; i++)
        {
            var chunk = chunks[i];
            Assert.Equal(7, chunk.PageNumber);
            Assert.InRange(chunk.TokenCount, 1, 500);
            Assert.Equal(tokenizer.CountTokens(chunk.Content), chunk.TokenCount);
            if (i == 0) continue;
            var previous = chunks[i - 1].Content;
            var offset = tokenizer.GetIndexByTokenCountFromEnd(previous, 100, out _, out var tokens);
            Assert.InRange(tokens, 97, 100);
            var overlap = previous[offset..];
            Assert.StartsWith(overlap, chunk.Content);
            rebuilt += chunk.Content[overlap.Length..];
        }
        Assert.Equal(input, rebuilt);
    }
}
