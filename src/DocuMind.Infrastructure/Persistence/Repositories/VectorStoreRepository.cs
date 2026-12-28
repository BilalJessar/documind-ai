using DocuMind.Application.Abstractions;
using DocuMind.Domain.Entities;
using DocuMind.Infrastructure.AI;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace DocuMind.Infrastructure.Persistence.Repositories;

public sealed class VectorStoreRepository(ApplicationDbContext db, AiOptions options) : IVectorStore
{
    private static Vector QueryVector(float[] vector)
    {
        if (vector.Length != DocumentChunk.Dimensions || !vector.All(float.IsFinite) || vector.All(v => v == 0))
            throw new ArgumentException("Invalid query embedding.", nameof(vector));
        return new Vector(vector);
    }

    public async Task<IReadOnlyList<CitationDto>> GetOverviewAsync(float[] vector, Guid documentId,
        CancellationToken cancellationToken)
    {
        // A generic summary question need not resemble the document text. Sample positions
        // from first to last using the (document_id, chunk_index) index. Keep the actual scores.
        // Limit only summary prompts to 900 source characters on the CPU model.
        // Keep the first and last samples even if the document has many pages.
        var query = QueryVector(vector);
        return await db.Database.SqlQuery<CitationDto>($"""
            WITH selected AS (
                SELECT id, file_name, total_chunks, least(total_chunks, {options.TopK}) AS sample_count
                FROM documents
                WHERE tenant_id = {db.TenantId} AND id = {documentId} AND status = 'Completed'
            )
            SELECT d.id AS "DocumentId", d.file_name AS "FileName", c.page_number AS "PageNumber",
                   left(c.content, 180) AS "Snippet", 1.0 - (c.embedding <=> {query}) AS "SimilarityScore"
            FROM selected d
            CROSS JOIN LATERAL generate_series(0, d.sample_count - 1) AS s(i)
            JOIN document_chunks c ON c.document_id = d.id
                AND c.chunk_index = round(s.i * (d.total_chunks - 1)::numeric / greatest(1, d.sample_count - 1))::int
            ORDER BY c.chunk_index
            """).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CitationDto>> SearchAsync(float[] vector, string question, Guid? documentId,
        CancellationToken cancellationToken)
    {
        // Keep the inner ORDER BY on the raw distance operator so pgvector can use HNSW.
        // Use lexical relevance to break distance ties within the nearest candidates.
        var query = QueryVector(vector);
        var rows = await db.Database.SqlQuery<CitationDto>($"""
            WITH candidates AS (
                SELECT d.id, d.file_name, c.page_number, c.content, c.chunk_index,
                       c.embedding <=> {query} AS distance
                FROM document_chunks AS c
                JOIN documents AS d ON d.id = c.document_id
                WHERE d.tenant_id = {db.TenantId} AND d.status = 'Completed'
                  AND ({documentId == null} OR d.id = {documentId.GetValueOrDefault()})
                ORDER BY c.embedding <=> {query}
                LIMIT {options.TopK * 4}
            )
            SELECT id AS "DocumentId", file_name AS "FileName", page_number AS "PageNumber",
                   content AS "Snippet", 1.0 - distance AS "SimilarityScore"
            FROM candidates
            WHERE distance < {options.MaxDistance}
            ORDER BY distance, ts_rank_cd(to_tsvector('simple', content),
                plainto_tsquery('simple', {question})) DESC, id, chunk_index
            LIMIT {options.TopK}
            """).ToListAsync(cancellationToken);
        return rows;
    }
}
