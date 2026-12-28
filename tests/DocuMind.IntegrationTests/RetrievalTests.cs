using DocuMind.Domain.Entities;
using DocuMind.Infrastructure.AI;
using DocuMind.Infrastructure.Persistence;
using DocuMind.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.IntegrationTests;

[Collection("PostgreSQL")]
public class RetrievalTests(PostgresFixture fixture)
{
    private static float[] Vector(float x, float y)
    {
        var vector = new float[DocumentChunk.Dimensions];
        vector[0] = x;
        vector[1] = y;
        return vector;
    }

    [Fact]
    public async Task Search_respects_scope_status_threshold_order_and_result_limit()
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var store = new VectorStoreRepository(db, new AiOptions());
        var a = new Document("a.txt", "text/plain", 100, new string('a', 64));
        var b = new Document("b.txt", "text/plain", 100, new string('b', 64));
        var pending = new Document("pending.txt", "text/plain", 100, new string('c', 64));
        a.MarkAsProcessing();
        a.MarkAsCompleted(7);
        b.MarkAsProcessing();
        b.MarkAsCompleted(1);
        db.Documents.AddRange(a, b, pending);
        for (var i = 0; i < 6; i++)
            db.DocumentChunks.Add(new(a.Id, i, i + 1, "Payment clause", 2, Vector(1, 0.1f * (i + 1))));
        db.DocumentChunks.Add(new(a.Id, 6, 7, "Unrelated", 1, Vector(0, 1)));
        var longClause = string.Concat(Enumerable.Repeat("Other policy ", 50));
        db.DocumentChunks.Add(new(b.Id, 0, 2, longClause, 100, Vector(1, 0)));
        db.DocumentChunks.Add(new(pending.Id, 0, 1, "Payment clause", 2, Vector(1, 0)));
        await db.SaveChangesAsync();

        var all = await store.SearchAsync(Vector(1, 0), "Payment", null, default);
        Assert.Equal(5, all.Count);
        Assert.Equal(b.Id, all[0].DocumentId);
        Assert.Equal(longClause, all[0].Snippet);
        Assert.Equal(1d, all[0].SimilarityScore, 5);
        var scoped = await store.SearchAsync(Vector(1, 0), "Payment", a.Id, default);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, scoped.Select(c => c.PageNumber));
        Assert.All(scoped, c => Assert.Equal("a.txt", c.FileName));
        Assert.Empty(await store.SearchAsync(Vector(0, 1), "Other", b.Id, default));
        Assert.Empty(await store.SearchAsync(Vector(1, 0), "Payment", Guid.NewGuid(), default));
        var overview = await store.GetOverviewAsync(Vector(-1, 0), a.Id, default);
        Assert.Equal(new[] { 1, 3, 4, 6, 7 }, overview.Select(c => c.PageNumber));
        Assert.All(overview, c => Assert.Equal(a.Id, c.DocumentId));
        var sample = Assert.Single(await store.GetOverviewAsync(Vector(0, 1), b.Id, default));
        Assert.Equal(longClause[..180], sample.Snippet);
        Assert.Empty(await store.GetOverviewAsync(Vector(1, 0), pending.Id, default));
        Assert.Empty(await store.GetOverviewAsync(Vector(1, 0), Guid.NewGuid(), default));
        db.Documents.RemoveRange(a, b, pending);
        await db.SaveChangesAsync();
    }
}
