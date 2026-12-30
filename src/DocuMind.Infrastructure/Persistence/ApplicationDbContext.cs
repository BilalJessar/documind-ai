using System.Text.Json;
using DocuMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Infrastructure.Persistence;

public sealed class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : DbContext(options)
{
    // Guid.Empty is the original local workspace. Authentication binds this scoped context once per request.
    public Guid TenantId { get; private set; }
    public void BindTenant(Guid tenantId)
    {
        if (tenantId == Guid.Empty || TenantId != Guid.Empty)
            throw new InvalidOperationException("Invalid workspace binding.");
        TenantId = tenantId;
    }

    public DbSet<Developer> Developers => Set<Developer>();
    public DbSet<DeveloperKey> DeveloperKeys => Set<DeveloperKey>();
    public DbSet<BrowserSession> BrowserSessions => Set<BrowserSession>();
    public DbSet<DailyUsage> DailyUsages => Set<DailyUsage>();
    public DbSet<SignupCount> SignupCounts => Set<SignupCount>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentChunk> DocumentChunks => Set<DocumentChunk>();
    public DbSet<DocumentSummary> DocumentSummaries => Set<DocumentSummary>();
    public DbSet<ChatSession> ChatSessions => Set<ChatSession>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("vector");
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);
        modelBuilder.Entity<Document>().HasQueryFilter(d => d.TenantId == TenantId);
        modelBuilder.Entity<DocumentChunk>().HasQueryFilter(c =>
            Documents.Any(d => d.Id == c.DocumentId && d.TenantId == TenantId));
        modelBuilder.Entity<DocumentSummary>(summary =>
        {
            summary.ToTable("document_summaries");
            summary.HasKey(s => s.DocumentId);
            summary.Property(s => s.DocumentId).ValueGeneratedNever();
            summary.Property(s => s.Content).HasColumnType("jsonb");
            summary.HasIndex(s => s.NextAttemptUtc);
            summary.HasOne<Document>().WithOne().HasForeignKey<DocumentSummary>(s => s.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
            summary.HasQueryFilter(s => Documents.Any(d => d.Id == s.DocumentId && d.TenantId == TenantId));
        });

        modelBuilder.Entity<Developer>(developer =>
        {
            developer.ToTable("developers");
            developer.Property(d => d.Name).HasMaxLength(80);
            developer.Property(d => d.OwnerTokenHash).HasMaxLength(64);
            developer.HasIndex(d => d.OwnerTokenHash).IsUnique();
        });
        modelBuilder.Entity<DeveloperKey>(key =>
        {
            key.ToTable("developer_keys");
            key.Property(k => k.Name).HasMaxLength(80);
            key.Property(k => k.TokenHash).HasMaxLength(64);
            key.HasIndex(k => k.TokenHash).IsUnique();
            key.HasOne<Developer>().WithMany().HasForeignKey(k => k.DeveloperId);
        });
        modelBuilder.Entity<BrowserSession>(session =>
        {
            session.ToTable("browser_sessions");
            session.HasKey(s => s.IdHash);
            session.Property(s => s.IdHash).HasMaxLength(64);
            session.Property(s => s.CredentialHash).HasMaxLength(64);
            session.Property(s => s.Role).HasMaxLength(16);
            session.HasIndex(s => s.ExpiresAtUtc);
            session.HasOne<Developer>().WithMany().HasForeignKey(s => s.DeveloperId);
        });
        modelBuilder.Entity<SignupCount>(signup =>
        {
            signup.ToTable("signup_counts");
            signup.HasKey(s => new { s.Day, s.ClientHash });
            signup.Property(s => s.ClientHash).HasMaxLength(64);
        });
        modelBuilder.Entity<DailyUsage>(usage =>
        {
            usage.ToTable("daily_usage");
            usage.HasKey(u => new { u.DeveloperId, u.Day });
            usage.HasOne<Developer>().WithMany().HasForeignKey(u => u.DeveloperId);
        });

        modelBuilder.Entity<ChatSession>(session =>
        {
            session.ToTable("chat_sessions");
            session.Property(s => s.Title).HasMaxLength(200);
            session.HasOne<Document>().WithMany().HasForeignKey(s => s.DocumentId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ChatMessage>(message =>
        {
            message.ToTable("chat_messages");
            message.Property(m => m.Role).HasConversion<string>().HasMaxLength(20);
            message.Property(m => m.CitationsJson).HasColumnType("jsonb");
            message.HasIndex(m => m.CitationsJson).HasMethod("gin");
            message.HasOne<ChatSession>().WithMany().HasForeignKey(m => m.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        foreach (var property in entity.GetProperties())
            property.SetColumnName(JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name));
    }
}
