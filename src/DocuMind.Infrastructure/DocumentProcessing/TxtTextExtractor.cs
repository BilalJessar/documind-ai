using System.Text;
using DocuMind.Application.Abstractions;

namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class TxtTextExtractor : ITextExtractor
{
    public string ContentType => "text/plain";

    public IEnumerable<TextPage> Extract(Stream input, CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false, true),
            detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var page = 1;
        foreach (var text in reader.ReadToEnd().Split('\f'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new TextPage(page++, text);
        }
    }
}
