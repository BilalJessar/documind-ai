using DocuMind.Application.Abstractions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class PdfPigTextExtractor : ITextExtractor
{
    public string ContentType => "application/pdf";

    public IEnumerable<TextPage> Extract(Stream input, CancellationToken cancellationToken = default)
    {
        using var pdf = PdfDocument.Open(input);
        foreach (var page in pdf.GetPages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new TextPage(page.Number, ContentOrderTextExtractor.GetText(page));
        }
    }
}
