using DocuMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocuMind.Infrastructure.Persistence.Configurations;

internal sealed class DocumentConfig : IEntityTypeConfiguration<Document>
{
    public void Configure(EntityTypeBuilder<Document> builder)
    {
        builder.ToTable("documents");
        builder.Property(d => d.FileName).HasMaxLength(255);
        builder.Property(d => d.ContentType).HasMaxLength(100);
        builder.Property(d => d.FileHashSha256).HasMaxLength(64);
        builder.HasIndex(d => new { d.TenantId, d.FileHashSha256 }).IsUnique();
        builder.Property(d => d.Status).HasConversion<string>().HasMaxLength(32).IsConcurrencyToken();
        builder.HasIndex(d => d.Status);
    }
}
