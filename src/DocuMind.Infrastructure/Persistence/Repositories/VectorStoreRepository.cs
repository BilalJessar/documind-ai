using DocuMind.Application.Abstractions;
using DocuMind.Domain.Entities;
using DocuMind.Infrastructure.AI;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace DocuMind.Infrastructure.Persistence.Repositories;

public sealed class VectorStoreRepository(ApplicationDbContext db, AiOptions options) : IVectorStore
{
    public async Task<IReadOnlyList<CitationDto>> SearchAsync(float[] vector, string question, Guid? documentId,
        CancellationToken cancellationToken)
    {
        if (vector.Length != DocumentChunk.Dimensions || !vector.All(float.IsFinite) || vector.All(v => v == 0))
            throw new ArgumentException("Invalid query embedding.", nameof(vector));

        // Keep the inner ORDER BY on the raw distance operator so pgvector can use HNSW.
        // Use lexical relevance to break distance ties within the nearest candidates.
        var query = new Vector(vector);
        var rows = await db.Database.SqlQuery<CitationDto>($"""
            WITH candidates AS (
                SELECT d.id, d.file_name, c.page_number, c.content, c.chunk_index,
                       c.embedding <=> {query} AS distance
                FROM document_chunks AS c
                JOIN documents AS d ON d.id = c.document_id
                WHERE d.status = 'Completed'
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
