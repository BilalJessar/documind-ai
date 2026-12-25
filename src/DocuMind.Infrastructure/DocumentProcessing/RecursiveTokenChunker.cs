using DocuMind.Application.Abstractions;
using Microsoft.ML.Tokenizers;

namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class RecursiveTokenChunker : ITextChunker
{
    public const int MaxTokens = 500;
    public const int Overlap = 100;

    private static readonly Tokenizer Tokenizer = TiktokenTokenizer.CreateForEncoding("cl100k_base");
    private static readonly string[] Separators = ["\n\n", ". ", "\n", " "];

    public IEnumerable<TextChunk> Split(TextPage page)
    {
        var text = page.Text.ReplaceLineEndings("\n").Trim();
        var start = 0;
        while (start < text.Length)
        {
            // Limit each tokenizer pass even for very long single-line documents.
            var length = Math.Min(8192, text.Length - start);
            if (char.IsHighSurrogate(text[start + length - 1])) length--;
            var window = text.Substring(start, length);
            var limit = Tokenizer.GetIndexByTokenCount(window, MaxTokens, out _, out _);
            var last = start + limit == text.Length;
            var end = last ? limit : FindBoundary(window[..limit], 0);
            if (end <= 0) throw new InvalidDataException("Unable to split document text.");

            var content = window[..end];
            var count = Tokenizer.CountTokens(content);
            if (!string.IsNullOrWhiteSpace(content))
                yield return new TextChunk(page.PageNumber, content, count);
            if (last) yield break;

            var advance = Tokenizer.GetIndexByTokenCountFromEnd(content, Overlap, out _, out _);
            start += advance > 0 ? advance : end;
        }
    }

    private static int FindBoundary(string prefix, int level)
    {
        if (level == Separators.Length) return prefix.Length;
        var separator = Separators[level];
        var index = prefix.LastIndexOf(separator, StringComparison.Ordinal);
        if (index >= 0)
        {
            var end = index + separator.Length;
            var tokens = Tokenizer.CountTokens(prefix[..end]);
            if (tokens is >= 300 and <= MaxTokens) return end;
        }
        return FindBoundary(prefix, level + 1);
    }
}
