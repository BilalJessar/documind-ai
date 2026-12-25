using DocuMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Pgvector;

namespace DocuMind.Infrastructure.Persistence.Configurations;

internal sealed class DocumentChunkConfig : IEntityTypeConfiguration<DocumentChunk>
{
    public void Configure(EntityTypeBuilder<DocumentChunk> builder)
    {
        builder.ToTable("document_chunks");
        builder.HasOne<Document>().WithMany().HasForeignKey(c => c.DocumentId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(c => new { c.DocumentId, c.ChunkIndex }).IsUnique();
        builder.Property(c => c.Embedding)
            .HasConversion(value => new Vector(value), vector => vector.ToArray(),
                new ValueComparer<float[]>(
                    (left, right) => left!.SequenceEqual(right!),
                    values => values.Aggregate(0, (hash, value) => HashCode.Combine(hash, value)),
                    values => values.ToArray()))
            .HasColumnType($"vector({DocumentChunk.Dimensions})");
        builder.HasIndex(c => c.Embedding).HasMethod("hnsw").HasOperators("vector_cosine_ops");
    }
}
