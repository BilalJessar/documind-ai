using System.Text;
using DocuMind.Application.Abstractions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class DocxTextExtractor : ITextExtractor
{
    public string ContentType => "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    public IEnumerable<TextPage> Extract(Stream input, CancellationToken cancellationToken = default)
    {
        using var file = WordprocessingDocument.Open(input, false,
            new OpenSettings { MaxCharactersInPart = 50_000_000 });
        var body = file.MainDocumentPart?.Document?.Body ?? throw new InvalidDataException("Missing DOCX body.");
        var page = new StringBuilder();
        var number = 1;
        // Word paginates dynamically. Only explicit page breaks are stable without a rendering engine.
        foreach (var paragraph in body.Descendants<Paragraph>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var element in paragraph.Descendants())
            {
                switch (element)
                {
                    case Text text:
                        page.Append(text.Text);
                        break;
                    case Break br when br.Type?.Value == BreakValues.Page:
                        yield return new TextPage(number++, page.ToString());
                        page.Clear();
                        break;
                    case Break or CarriageReturn:
                        page.AppendLine();
                        break;
                    case TabChar:
                        page.Append('\t');
                        break;
                }
            }
            page.Append("\n\n");
        }
        yield return new TextPage(number, page.ToString());
    }
}
