using System.IO.Compression;
using System.Text;
using System.Xml;
using DocuMind.Application.Documents;

namespace DocuMind.Infrastructure.DocumentProcessing;

public static class UploadValidator
{
    public const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    public static string? Detect(string fileName, string contentType, Stream content)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 255 || fileName.Any(char.IsControl)
            || content.Length is <= 0 or > IDocumentService.MaxBytes) return null;

        var expected = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".docx" => Docx,
            ".txt" => "text/plain",
            _ => null
        };
        var mime = contentType.Split(';')[0].Trim().ToLowerInvariant();
        if (expected is null || (mime is not ("" or "application/octet-stream") && mime != expected))
            return null;

        try
        {
            content.Position = 0;
            var valid = expected switch
            {
                "application/pdf" => IsPdf(content),
                Docx => IsDocx(content),
                _ => IsText(content)
            };
            return valid ? expected : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException or XmlException)
        {
            return null;
        }
        finally { content.Position = 0; }
    }

    private static bool IsPdf(Stream content)
    {
        Span<byte> header = stackalloc byte[5];
        if (content.ReadAtLeast(header, header.Length, false) < 5 || !header.SequenceEqual("%PDF-"u8))
            return false;
        Span<byte> trailer = stackalloc byte[(int)Math.Min(content.Length, 1024)];
        content.Position = content.Length - trailer.Length;
        content.ReadExactly(trailer);
        return trailer.IndexOf("%%EOF"u8) >= 0;
    }

    private static bool IsDocx(Stream content)
    {
        Span<byte> header = stackalloc byte[4];
        if (content.ReadAtLeast(header, 4, false) < 4 || !header.SequenceEqual("PK\x03\x04"u8)) return false;
        content.Position = 0;
        using var zip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > 4096 || zip.GetEntry("[Content_Types].xml") is null
            || zip.GetEntry("word/document.xml") is not { } document) return false;
        long remaining = 100 * 1024 * 1024;
        foreach (var entry in zip.Entries)
        {
            if (entry.Length > remaining || entry.Name.Equals("vbaProject.bin", StringComparison.OrdinalIgnoreCase))
                return false;
            remaining -= entry.Length;
        }
        using var xml = document.Open();
        using var reader = XmlReader.Create(xml, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 50_000_000
        });
        return reader.MoveToContent() == XmlNodeType.Element && reader.LocalName == "document"
            && reader.NamespaceURI is "http://schemas.openxmlformats.org/wordprocessingml/2006/main"
                or "http://purl.oclc.org/ooxml/wordprocessingml/main";
    }

    private static bool IsText(Stream content)
    {
        using var reader = new StreamReader(content, new UTF8Encoding(false, true), true, leaveOpen: true);
        Span<char> buffer = stackalloc char[4096];
        var hasText = false;
        int read;
        while ((read = reader.Read(buffer)) > 0)
        {
            if (!hasText && buffer[..read].StartsWith("%PDF-")) return false;
            foreach (var ch in buffer[..read])
            {
                if (char.IsControl(ch) && ch is not ('\r' or '\n' or '\t' or '\f')) return false;
                if (!char.IsWhiteSpace(ch)) hasText = true;
            }
        }
        return hasText;
    }
}
