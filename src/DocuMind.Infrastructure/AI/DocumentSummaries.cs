using System.Numerics.Tensors;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Infrastructure.AI;

// Only the server assigns chunk indexes. Model source numbers are local to a single prompt.
internal sealed record SummaryPoint(int ChunkIndex, string Text);

internal sealed record OverviewLine(int Source, string Text);
internal sealed record Overview(OverviewLine Subject, OverviewLine Detail)
{
    public static IEnumerable<OverviewLine> Read(string json, int count)
    {
        Overview? result;
        try { result = JsonSerializer.Deserialize<Overview>(json); }
        catch (JsonException) { yield break; }
        if (result is null) yield break;
        foreach (var point in new[] { result.Subject, result.Detail })
        {
            if (point is null || point.Source < 1 || point.Source > count || string.IsNullOrWhiteSpace(point.Text))
                continue;
            var sentence = point.Text.ReplaceLineEndings(" ").Trim();
            // A sampled chunk may start inside a hyphenated word. Skip copied word endings.
            if (sentence.Length > 1 && sentence[0] == '-' && char.IsLetter(sentence[1])) continue;
            yield return point with { Text = sentence };
        }
    }
}

public sealed class DocumentSummaries(ApplicationDbContext db)
{
    public async Task<IReadOnlyList<(string Text, CitationDto Source)>> GetAsync(
        Guid documentId, float[] query, CancellationToken token)
    {
        var row = await db.DocumentSummaries.AsNoTracking().SingleOrDefaultAsync(s => s.DocumentId == documentId, token);
        if (row is null)
        {
            // Older uploads have no work item. Concurrent first requests share the primary key.
            // Lock the parent only for this statement so deletion cannot race the FK insert.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO document_summaries (document_id, next_attempt_utc, attempts)
                SELECT id, now(), 0 FROM documents
                WHERE id = {documentId} AND tenant_id = {db.TenantId} AND status = 'Completed'
                FOR KEY SHARE
                ON CONFLICT (document_id) DO NOTHING
                """, token);
            return [];
        }
        if (row.Content is null) return [];

        var points = JsonSerializer.Deserialize<SummaryPoint[]>(row.Content)!;
        var indexes = points.Select(p => p.ChunkIndex).ToArray();
        var chunks = await (from c in db.DocumentChunks
                            join d in db.Documents on c.DocumentId equals d.Id
                            where c.DocumentId == documentId && indexes.Contains(c.ChunkIndex)
                            select new { c.ChunkIndex, d.FileName, c.PageNumber, c.Content, c.Embedding })
            .ToDictionaryAsync(c => c.ChunkIndex, token);
        var result = new List<(string, CitationDto)>();
        foreach (var point in points)
        {
            if (!chunks.TryGetValue(point.ChunkIndex, out var chunk)) continue;
            // A small model sometimes repeats the first sentence of a longer
            // point as its detail. Only suppress it for the same original chunk.
            if (points.Any(other => other.ChunkIndex == point.ChunkIndex &&
                    other.Text.StartsWith(point.Text + " ", StringComparison.OrdinalIgnoreCase)))
                continue;
            result.Add((point.Text, new CitationDto(documentId, chunk.FileName, chunk.PageNumber, chunk.Content,
                TensorPrimitives.CosineSimilarity(query, chunk.Embedding))));
        }
        return result;
    }
}
