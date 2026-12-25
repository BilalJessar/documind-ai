using System.Text;
using DocuMind.Infrastructure.DocumentProcessing;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace DocuMind.UnitTests;

public class ExtractorTests
{
    [Fact]
    public void Pdf_retains_physical_page_numbers()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var text in new[] { "First clause", "Second clause" })
            builder.AddPage(300, 300).AddText(text, 12, new PdfPoint(20, 200), font);

        using var input = new MemoryStream(builder.Build());
        var pages = new PdfPigTextExtractor().Extract(input).ToArray();
        Assert.Equal(2, pages.Length);
        Assert.Equal(2, pages[1].PageNumber);
        Assert.Contains("Second clause", pages[1].Text);
    }

    [Fact]
    public void Docx_retains_explicit_page_breaks()
    {
        using var input = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(input, WordprocessingDocumentType.Document))
        {
            doc.AddMainDocumentPart().Document = new Document(new Body(new Paragraph(
                new Run(new Text("One"), new Break { Type = BreakValues.Page }, new Text("Two")))));
        }
        input.Position = 0;
        var pages = new DocxTextExtractor().Extract(input).ToArray();
        Assert.Equal("One", pages[0].Text);
        Assert.Equal("Two", pages[1].Text.Trim());
        Assert.Equal(2, pages[1].PageNumber);
    }

    [Fact]
    public void Txt_preserves_unicode_and_form_feeds()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("معاہدہ\fPolicy"));
        var pages = new TxtTextExtractor().Extract(input).ToArray();
        Assert.Equal("معاہدہ", pages[0].Text);
        Assert.Equal("Policy", pages[1].Text);
        Assert.Equal(2, pages[1].PageNumber);
    }
}
