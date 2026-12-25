using System.Text;
using System.Text.RegularExpressions;
using DocuMind.Application.Abstractions;

namespace DocuMind.Infrastructure.AI;

public sealed class KrokiDiagramClient(HttpClient http, AiOptions options) : IDiagramClient
{
    public bool IsEnabled => options.EnableDiagrams;

    public async Task<byte[]> RenderAsync(string answer, CancellationToken cancellationToken)
    {
        if (!IsEnabled) throw new InvalidOperationException("External diagrams are disabled.");

        // Only plain labels leave the application. Do not accept diagram code or include file names.
        var diagram = new StringBuilder("flowchart TD\n");
        var index = 0;
        foreach (var line in answer.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(12))
        {
            var claim = line.Split("[Source:", 2)[0].Trim();
            var label = Regex.Replace(claim, @"[^\p{L}\p{M}\p{N} .,%-]", " ");
            if (string.IsNullOrWhiteSpace(label)) continue;
            diagram.AppendLine($"n{index}[\"{label[..Math.Min(160, label.Length)]}\"]");
            if (index > 0) diagram.AppendLine($"n{index - 1} --> n{index}");
            index++;
        }
        if (index == 0) throw new InvalidDataException("No diagram steps found.");
        using var content = new StringContent(diagram.ToString(), Encoding.UTF8, "text/plain");
        using var response = await http.PostAsync("mermaid/svg", content, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "image/svg+xml")
            throw new InvalidDataException("Expected an SVG diagram.");
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }
}
