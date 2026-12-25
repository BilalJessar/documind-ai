using System.Text;
using DocuMind.Application.Documents;
using DocuMind.Infrastructure.DocumentProcessing;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace DocuMind.UnitTests;

public class UploadTests
{
    [Theory]
    [InlineData("x.exe", "text/plain", "hello")]
    [InlineData("x.pdf", "application/pdf", "invalid")]
    [InlineData("x.pdf", "application/pdf", "%PDF-1.7")]
    [InlineData("x.docx", "application/octet-stream", "PK\u0003\u0004fake")]
    [InlineData("x.txt", "text/plain", "a\0b")]
    [InlineData("x.txt", "text/plain", "%PDF-1.5 text")]
    [InlineData("x.txt", "text/plain", "   ")]
    [InlineData("x.txt", "application/pdf", "plain")]
    public void Rejects_invalid_uploads(string name, string type, string content)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(content));
        Assert.Null(UploadValidator.Detect(name, type, input));
    }

    [Fact]
    public void Accepts_open_xml_and_rewinds_stream()
    {
        using var input = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(input, WordprocessingDocumentType.Document))
            doc.AddMainDocumentPart().Document = new Document(new Body(new Paragraph(new Run(new Text("Terms")))));
        Assert.Equal(UploadValidator.Docx, UploadValidator.Detect("terms.DOCX", "application/octet-stream", input));
        Assert.Equal(0, input.Position);
    }

    [Fact]
    public void Checks_limit_in_bytes()
    {
        var bytes = new byte[IDocumentService.MaxBytes + 1];
        Array.Fill(bytes, (byte)'a');
        using var input = new MemoryStream(bytes);
        Assert.Null(UploadValidator.Detect("policy.txt", "text/plain", input));
        input.SetLength(IDocumentService.MaxBytes);
        Assert.Equal("text/plain", UploadValidator.Detect("policy.txt", "text/plain; charset=utf-8", input));
    }
}
