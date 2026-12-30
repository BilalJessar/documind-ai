using System.Security.Cryptography;
using System.Text;
using DocuMind.Application.Abstractions;
using DocuMind.Domain.Entities;
using DocuMind.Domain.Enums;
using DocuMind.Infrastructure.DocumentProcessing;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DocuMind.IntegrationTests;

[Collection("PostgreSQL")]
public class IngestionTests(PostgresFixture fixture)
{
    private static async Task<Document> SaveUploadAsync(IServiceProvider services, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var document = new Document("policy.txt", "text/plain", bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)));
        var storage = services.GetRequiredService<DocumentStorage>();
        await File.WriteAllBytesAsync(storage.PathFor(document.Id), bytes);
        var db = services.GetRequiredService<ApplicationDbContext>();
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return document;
    }

    [Fact]
    public async Task Worker_continues_after_a_failed_batch_and_stores_complete_vectors()
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var text = string.Join('\f', Enumerable.Range(1, 10).Select(i => $"Clause {i}"));
        var bad = await SaveUploadAsync(services, text + "\ffail");
        var good = await SaveUploadAsync(services, text + "\fFinal clause");
        var queue = services.GetRequiredService<IIngestionQueue>();
        var worker = services.GetRequiredService<IHostedService>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await worker.StartAsync(timeout.Token);
        try
        {
            await queue.EnqueueAsync(bad.Id, timeout.Token);
            await queue.EnqueueAsync(good.Id, timeout.Token);
            do
            {
                await Task.Delay(100, timeout.Token);
                await db.Entry(good).ReloadAsync(timeout.Token);
            } while (good.Status is DocumentStatus.Pending or DocumentStatus.Processing);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        await db.Entry(bad).ReloadAsync();
        Assert.Equal(DocumentStatus.Failed, bad.Status);
        Assert.NotNull(bad.ErrorMessage);
        Assert.False(await db.DocumentChunks.AnyAsync(c => c.DocumentId == bad.Id));
        Assert.Equal(DocumentStatus.Completed, good.Status);
        Assert.Equal(11, good.TotalChunks);
        Assert.Equal(new[] { 10, 1, 10, 1 }, services.GetRequiredService<BatchRecorder>().Sizes.ToArray());
        var chunks = await db.DocumentChunks.Where(c => c.DocumentId == good.Id)
            .OrderBy(c => c.ChunkIndex).ToListAsync();
        Assert.Equal(11, chunks.Count);
        Assert.Equal(11, chunks[^1].PageNumber);
        Assert.Equal("Final clause", chunks[^1].Content);
        Assert.All(chunks, c => Assert.Equal(768, c.Embedding.Length));

        await services.GetRequiredService<DocumentIngestor>().ProcessAsync(good.Id, CancellationToken.None);
        await db.Documents.Where(d => d.Id == good.Id).ExecuteDeleteAsync();
        Assert.False(await db.DocumentChunks.AnyAsync(c => c.DocumentId == good.Id));
    }

    [Fact]
    public async Task Migration_enforces_unique_hash_and_creates_cosine_index()
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var document = await SaveUploadAsync(scope.ServiceProvider, "duplicate");
        var indexes = await db.Database.SqlQueryRaw<string>(
            "SELECT indexdef FROM pg_indexes WHERE tablename = 'document_chunks'").ToListAsync();
        Assert.Contains(indexes, sql => sql.Contains("USING hnsw") && sql.Contains("vector_cosine_ops"));
        db.Documents.Add(new Document("copy.txt", "text/plain", 9, document.FileHashSha256));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        // Do not leave a pending upload for the next host in the shared database.
        await db.Documents.Where(d => d.Id == document.Id).ExecuteDeleteAsync();
        File.Delete(scope.ServiceProvider.GetRequiredService<DocumentStorage>().PathFor(document.Id));
    }
}
