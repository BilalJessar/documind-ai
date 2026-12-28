using DocuMind.Application.Abstractions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class PdfPigTextExtractor(IPdfPageOcr? ocr = null) : ITextExtractor
{
    public string ContentType => "application/pdf";

    public IEnumerable<TextPage> Extract(Stream input, CancellationToken cancellationToken = default)
    {
        using var pdf = PdfDocument.Open(input);
        foreach (var page in pdf.GetPages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = ContentOrderTextExtractor.GetText(page);
            if (ocr is not null && string.IsNullOrWhiteSpace(text))
            {
                try { text = ocr.Read(input, page.Number, cancellationToken); }
                catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Retry just this page with a fresh renderer and a fresh working directory.
                    text = ocr.Read(input, page.Number, cancellationToken);
                }
            }
            yield return new TextPage(page.Number, text);
        }
    }
}
