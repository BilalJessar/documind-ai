using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Domain.Entities;
using DocuMind.Domain.Enums;
using DocuMind.Infrastructure.DocumentProcessing;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.IntegrationTests;

[Collection("PostgreSQL")]
public class IngestionRecoveryTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly AsyncServiceScope scope = fixture.Services.CreateAsyncScope();
    private readonly List<Guid> ids = [];
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
    private ApplicationDbContext Db => scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    private DocumentStorage Storage => scope.ServiceProvider.GetRequiredService<DocumentStorage>();
    private static float[] Vector() => Enumerable.Repeat(1f, DocumentChunk.Dimensions).ToArray();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await Db.Documents.Where(d => ids.Contains(d.Id)).ExecuteDeleteAsync();
        foreach (var id in ids) File.Delete(Storage.PathFor(id));
        await scope.DisposeAsync();
        timeout.Dispose();
    }

    private async Task<Document> SeedAsync(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var doc = new Document("restart.txt", "text/plain", bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes))) { TenantId = Db.TenantId };
        ids.Add(doc.Id);
        await File.WriteAllBytesAsync(Storage.PathFor(doc.Id), bytes);
        Db.Documents.Add(doc);
        return doc;
    }

    private WebApplicationFactory<Program> Restart(Probe probe) =>
        fixture.CreateApi("http://127.0.0.1:11434").WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IEmbeddingGenerator>(probe)));

    private async Task WaitForCompletionAsync(Guid id)
    {
        while (true)
        {
            var status = await Db.Documents.Where(d => d.Id == id).Select(d => d.Status).SingleAsync(timeout.Token);
            if (status == DocumentStatus.Completed) return;
            Assert.NotEqual(DocumentStatus.Failed, status);
            await Task.Delay(30, timeout.Token);
        }
    }

    [Fact]
    public async Task Restart_recovers_a_pending_document_without_an_http_tenant()
    {
        Db.BindTenant(Guid.NewGuid());
        var pending = await SeedAsync("Tenant document");
        await Db.SaveChangesAsync();
        await using var api = Restart(new Probe());
        using var client = api.CreateClient();
        await WaitForCompletionAsync(pending.Id);
        Assert.Equal("Tenant document", await Db.DocumentChunks.Select(c => c.Content).SingleAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/documents/{pending.Id}")).StatusCode);
    }

    [Fact]
    public async Task Interrupted_processing_restarts_once_and_replaces_partial_chunks()
    {
        Db.BindTenant(Guid.NewGuid());
        var doc = await SeedAsync("First page\fSecond page");
        await Db.SaveChangesAsync();
        var interrupted = new Probe(pause: true);
        await using (var first = Restart(interrupted))
        {
            using var client = first.CreateClient();
            await interrupted.Started.Task.WaitAsync(timeout.Token);
        }
        await Db.Entry(doc).ReloadAsync();
        Assert.Equal(DocumentStatus.Processing, doc.Status);
        // Simulate a leftover chunk at the same index as the first recovered page.
        Db.DocumentChunks.Add(new DocumentChunk(doc.Id, 0, 1, "stale", 1, Vector()));
        await Db.SaveChangesAsync();

        var probe = new Probe();
        await using var api = Restart(probe);
        using var restarted = api.CreateClient();
        await WaitForCompletionAsync(doc.Id);
        await Db.Entry(doc).ReloadAsync();
        Assert.Equal(2, doc.TotalChunks);
        Assert.Equal(new[] { "First page", "Second page" },
            await Db.DocumentChunks.OrderBy(c => c.ChunkIndex).Select(c => c.Content).ToArrayAsync());
        Assert.Equal(new[] { "First page", "Second page" }, probe.Inputs.ToArray());
    }

    [Fact]
    public async Task Three_interrupted_retries_fail_only_the_active_document_and_manual_reprocess_resets_it()
    {
        var interrupted = await SeedAsync("Interrupted");
        interrupted.MarkAsProcessing();
        Db.Entry(interrupted).Property(d => d.CreatedAtUtc).CurrentValue = DateTime.UtcNow.AddDays(-1);
        var waiting = await SeedAsync("Still waiting");
        await Db.SaveChangesAsync();

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var paused = new Probe(pause: true);
            await using var host = Restart(paused);
            using var client = host.CreateClient();
            await paused.Started.Task.WaitAsync(timeout.Token);
            Assert.Equal("Interrupted", Assert.Single(paused.Inputs));
            await Db.Entry(interrupted).ReloadAsync();
            await Db.Entry(waiting).ReloadAsync();
            Assert.Equal(DocumentStatus.Processing, interrupted.Status);
            Assert.Equal(attempt, interrupted.RecoveryRetries);
            Assert.Equal(DocumentStatus.Pending, waiting.Status);
            Assert.Null(waiting.RecoveryRetries);
        }

        Db.DocumentChunks.Add(new DocumentChunk(interrupted.Id, 0, 1, "partial", 1, Vector()));
        await Db.SaveChangesAsync();
        var probe = new Probe();
        await using var api = Restart(probe).WithWebHostBuilder(host =>
            host.UseSetting("WorkspaceLimits:MaxDocuments", "1"));
        using var restarted = api.CreateClient();
        await WaitForCompletionAsync(waiting.Id);
        Assert.Equal("Still waiting", Assert.Single(probe.Inputs));
        await Db.Entry(interrupted).ReloadAsync();
        Assert.Equal(DocumentStatus.Failed, interrupted.Status);
        Assert.Equal(3, interrupted.RecoveryRetries);
        Assert.NotNull(interrupted.ProcessedAtUtc);
        Assert.Contains("retry limit", interrupted.ErrorMessage);
        Assert.False(await Db.DocumentChunks.AnyAsync(c => c.DocumentId == interrupted.Id));

        // Existing rows may exceed a reduced limit. Reprocessing uses the original file.
        using var blocked = await ApiTestHelpers.Upload(restarted, "extra.txt", "text/plain", "extra"u8.ToArray());
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        using var retry = await restarted.PostAsync($"/api/v1/documents/{interrupted.Id}/reprocess", null);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        await WaitForCompletionAsync(interrupted.Id);
        await Db.Entry(interrupted).ReloadAsync();
        Assert.Null(interrupted.RecoveryRetries);
        Assert.Null(interrupted.ErrorMessage);
        Assert.Equal("Interrupted", await Db.DocumentChunks.Where(c => c.DocumentId == interrupted.Id)
            .Select(c => c.Content).SingleAsync());
    }

    [Fact]
    public async Task Zero_retries_stops_interrupted_tenant_work_but_allows_the_first_pending_attempt()
    {
        Db.BindTenant(Guid.NewGuid());
        var active = await SeedAsync("Old processing");
        active.MarkAsProcessing();
        var pending = await SeedAsync("Fresh pending");
        await Db.SaveChangesAsync();
        var probe = new Probe();
        await using var api = Restart(probe).WithWebHostBuilder(host =>
            host.UseSetting("WorkspaceLimits:MaxRecoveryRetries", "0"));
        using var client = api.CreateClient();
        await WaitForCompletionAsync(pending.Id);
        await Db.Entry(active).ReloadAsync();
        Assert.Equal(DocumentStatus.Failed, active.Status);
        Assert.Equal("Fresh pending", Assert.Single(probe.Inputs));
    }

    [Fact]
    public async Task Backlog_above_channel_capacity_recovers_oldest_first_while_accepting_a_live_upload()
    {
        var start = DateTime.UtcNow.AddDays(-1);
        var expected = Enumerable.Range(0, 105).Select(i => $"Backlog {i}").ToArray();
        for (var i = expected.Length - 1; i >= 0; i--)
        {
            var document = await SeedAsync(expected[i]);
            Db.Entry(document).Property(d => d.CreatedAtUtc).CurrentValue = start.AddMinutes(i);
        }
        await Db.SaveChangesAsync();
        var probe = new Probe(pause: true);
        await using var api = Restart(probe);
        using var client = await Task.Run(() => api.CreateClient()).WaitAsync(timeout.Token);
        await probe.Started.Task.WaitAsync(timeout.Token);
        // Simulate an upload whose database insert was visible to the startup
        // snapshot before its queue write. A new upload follows that duplicate ID.
        var queue = api.Services.GetRequiredService<IIngestionQueue>();
        await queue.EnqueueAsync(ids[0], timeout.Token);
        using var upload = await ApiTestHelpers.Upload(client, "live.txt", "text/plain",
            Encoding.UTF8.GetBytes("Live upload")).WaitAsync(timeout.Token);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var live = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        ids.Add(live);
        probe.Resume.SetResult();
        await WaitForCompletionAsync(live);
        Assert.Equal(expected.Append("Live upload"), probe.Inputs.ToArray());
        Assert.Equal(ids.Count, await Db.Documents.CountAsync(d =>
            ids.Contains(d.Id) && d.Status == DocumentStatus.Completed && d.TotalChunks == 1));
        Assert.Equal(ids.Count, await Db.DocumentChunks.CountAsync(c => ids.Contains(c.DocumentId)));
    }

    [Fact]
    public async Task Failed_recovery_is_not_repeated_and_the_worker_still_accepts_uploads()
    {
        var pending = await SeedAsync("Waiting for next restart");
        await Db.SaveChangesAsync();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Probe();
        await using var api = Restart(probe).WithWebHostBuilder(host => host.ConfigureTestServices(services =>
            services.AddScoped<ApplicationDbContext>(sp =>
            {
                if (attempted.TrySetResult()) throw new InvalidOperationException("Simulated startup failure");
                return new ApplicationDbContext(sp.GetRequiredService<DbContextOptions<ApplicationDbContext>>());
            })));
        using var client = api.CreateClient();
        await attempted.Task.WaitAsync(timeout.Token);
        using var upload = await ApiTestHelpers.Upload(client, "new.txt", "text/plain",
            Encoding.UTF8.GetBytes("After recovery failure")).WaitAsync(timeout.Token);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var id = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        ids.Add(id);
        await WaitForCompletionAsync(id);
        await Db.Entry(pending).ReloadAsync();
        Assert.Equal(DocumentStatus.Pending, pending.Status);
        Assert.Equal("After recovery failure", Assert.Single(probe.Inputs));
    }

    [Fact]
    public async Task Completed_and_failed_documents_keep_their_state_and_content()
    {
        var completed = await SeedAsync("Already complete");
        completed.MarkAsProcessing();
        completed.MarkAsCompleted(1);
        Db.DocumentChunks.Add(new DocumentChunk(completed.Id, 0, 1, "Original", 1, Vector()));
        var failed = await SeedAsync("Previously failed");
        failed.MarkAsProcessing();
        failed.MarkAsFailed("Original failure");
        var pending = await SeedAsync("Recover this");
        await Db.SaveChangesAsync();
        var before = await Db.Documents.AsNoTracking().Where(d => d.Id == completed.Id || d.Id == failed.Id)
            .OrderBy(d => d.Id).ToArrayAsync();
        var probe = new Probe();
        await using var api = Restart(probe);
        using var client = api.CreateClient();
        await WaitForCompletionAsync(pending.Id);
        foreach (var original in before)
            Assert.Equivalent(original, await Db.Documents.AsNoTracking().SingleAsync(d => d.Id == original.Id));
        Assert.Equal("Original", await Db.DocumentChunks.Where(c => c.DocumentId == completed.Id)
            .Select(c => c.Content).SingleAsync());
        Assert.Equal("Recover this", Assert.Single(probe.Inputs));
    }

    private sealed class Probe(bool pause = false) : IEmbeddingGenerator
    {
        public ConcurrentQueue<string> Inputs { get; } = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<float[]>> GenerateAsync(IReadOnlyList<string> texts, CancellationToken token)
        {
            foreach (var text in texts) Inputs.Enqueue(text);
            Started.TrySetResult();
            if (pause) await Resume.Task.WaitAsync(token);
            return texts.Select(_ => Vector()).ToArray();
        }
    }
}
