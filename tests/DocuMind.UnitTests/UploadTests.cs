using System.IO.Compression;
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
    [InlineData("empty.txt", "text/plain", "")]
    [InlineData("no-extension", "text/plain", "hello")]
    [InlineData("bad\nname.txt", "text/plain", "hello")]
    [InlineData("x.pdf.txt", "text/plain", "%PDF-1.7\n%%EOF")]
    [InlineData("x.pdf", "application/pdf", "%%EOF\n%PDF-1.7")]
    public void Rejects_invalid_uploads(string name, string type, string content)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(content));
        Assert.Null(UploadValidator.Detect(name, type, input));
    }

    [Theory]
    [InlineData(255, true)]
    [InlineData(256, false)]
    public void Filename_length_includes_extension(int length, bool valid)
    {
        using var input = new MemoryStream("terms"u8.ToArray());
        var name = new string('a', length - 4) + ".txt";
        Assert.Equal(valid, UploadValidator.Detect(name, "text/plain", input) is not null);
    }

    [Theory]
    [InlineData("text/plain; charset=utf-8")]
    [InlineData("APPLICATION/OCTET-STREAM")]
    [InlineData("")]
    public void Detects_unicode_text_and_preserves_the_stream(string mime)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("\uFEFFمعاہدہ\tpolicy\r\n\fPage two"));
        input.Position = input.Length;
        Assert.Equal("text/plain", UploadValidator.Detect("terms.TXT", mime, input));
        Assert.Equal(0, input.Position);
    }

    [Fact]
    public void Rejects_invalid_utf8_even_after_a_valid_buffer()
    {
        using var input = new MemoryStream([.. Encoding.UTF8.GetBytes(new string('a', 5000)), 0xc3, 0x28]);
        Assert.Null(UploadValidator.Detect("terms.txt", "text/plain", input));
        Assert.Equal(0, input.Position);
    }

    [Theory]
    [InlineData(1019, true)]
    [InlineData(1020, false)]
    public void Requires_the_entire_pdf_end_marker_in_the_last_kibibyte(int padding, bool valid)
    {
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.7\n%%EOF" + new string(' ', padding));
        using var input = new MemoryStream(bytes);
        Assert.Equal(valid, UploadValidator.Detect("scan.PDF", "application/pdf", input) is not null);
        Assert.Equal(0, input.Position);
    }

    [Theory]
    [InlineData(false, true, false, "http://schemas.openxmlformats.org/wordprocessingml/2006/main")]
    [InlineData(true, false, false, "http://schemas.openxmlformats.org/wordprocessingml/2006/main")]
    [InlineData(true, true, true, "http://schemas.openxmlformats.org/wordprocessingml/2006/main")]
    [InlineData(true, true, false, "urn:unrelated")]
    public void Rejects_incomplete_macro_or_non_word_archives(bool types, bool body, bool macro, string ns)
    {
        using var input = new MemoryStream();
        using (var archive = new ZipArchive(input, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (types) archive.CreateEntry("[Content_Types].xml");
            if (macro) archive.CreateEntry("word/VbaProject.bin");
            if (body)
            {
                using var writer = new StreamWriter(archive.CreateEntry("word/document.xml").Open());
                writer.Write($"<document xmlns=\"{ns}\"/>");
            }
        }
        Assert.Null(UploadValidator.Detect("policy.docx", UploadValidator.Docx, input));
        Assert.Equal(0, input.Position);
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
