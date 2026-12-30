using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Domain.Entities;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DocuMind.IntegrationTests.ApiTestHelpers;

namespace DocuMind.IntegrationTests;

[Collection("PostgreSQL")]
public sealed class DeveloperAccessTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly TestModelServer model = new();
    private readonly string admin = Guid.NewGuid().ToString("N");
    private string dailyLimit = "1000";
    private WebApplicationFactory<Program> factory = null!;
    private const string Keys = "/api/v1/keys";
    private const string Docs = "/api/v1/documents";

    public async Task InitializeAsync()
    {
        await model.StartAsync();
        factory = CreateFactory();
    }

    private WebApplicationFactory<Program> CreateFactory() =>
        fixture.CreateApi(model.Endpoint).WithWebHostBuilder(host =>
        {
            host.UseSetting("DeveloperAccess:Enabled", "true");
            host.UseSetting("DeveloperAccess:AdminToken", admin);
            host.UseSetting("DeveloperAccess:DailyLimit", dailyLimit);
        });

    public async Task DisposeAsync()
    {
        await factory.DisposeAsync();
        await model.DisposeAsync();
    }

    private HttpClient Client(string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Create(HttpClient client, string path, string name)
    {
        using var response = await client.PostAsJsonAsync(path, new { name });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<HttpClient> Owner(string name)
    {
        using var op = Client(admin);
        var result = await Create(op, "/api/v1/developers", name);
        return Client(result.GetProperty("ownerToken").GetString()!);
    }

    private async Task<HttpClient> Application(HttpClient owner) =>
        Client((await Create(owner, Keys, "sample")).GetProperty("apiKey").GetString()!);

    [Theory]
    [InlineData("1", "100", "Workspace document limit reached.")]
    [InlineData("10", "4", "Workspace storage limit exceeded.")]
    public async Task Concurrent_uploads_share_capacity_across_keys_but_not_workspaces(
        string count, string bytes, string expected)
    {
        factory = factory.WithWebHostBuilder(host =>
        {
            host.UseSetting("WorkspaceLimits:MaxDocuments", count);
            host.UseSetting("WorkspaceLimits:MaxStorageBytes", bytes);
        });
        using var owner = await Owner("Limited");
        using var a = await Application(owner);
        using var b = Client((await Create(owner, Keys, "second")).GetProperty("apiKey").GetString()!);
        var files = new[] { "left"u8.ToArray(), "next"u8.ToArray() };
        var results = await Task.WhenAll(Upload(a, "a.txt", "text/plain", files[0]),
            Upload(b, "b.txt", "text/plain", files[1], Docs));
        using var accepted = Assert.Single(results, r => r.StatusCode == HttpStatusCode.Accepted);
        using var rejected = Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(expected, (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());
        var id = (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(1, (await b.GetFromJsonAsync<JsonElement>(Docs)).GetProperty("total").GetInt32());
        using var duplicate = await Upload(b, "copy.txt", "text/plain", files[Array.IndexOf(results, accepted)]);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(id, (await duplicate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("documentId").GetGuid());

        using var other = await Owner("Independent");
        using var app = await Application(other);
        using var independent = await Upload(app, "other.txt", "text/plain", files[0], Docs);
        Assert.Equal(HttpStatusCode.Accepted, independent.StatusCode);
        using var deleted = await a.DeleteAsync($"{Docs}/{id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var replacement = await Upload(b, "new.txt", "text/plain", "more"u8.ToArray(), Docs);
        Assert.Equal(HttpStatusCode.Accepted, replacement.StatusCode);
        (await app.DeleteAsync(independent.Headers.Location)).EnsureSuccessStatusCode();
        (await b.DeleteAsync(replacement.Headers.Location)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Lower_storage_limit_preserves_existing_files_and_blocks_only_new_uploads()
    {
        using var owner = await Owner("Existing files");
        using var app = await Application(owner);
        var id = await Add(app, "existing.txt");
        var key = app.DefaultRequestHeaders.Authorization!.Parameter!;
        await factory.DisposeAsync();
        factory = CreateFactory().WithWebHostBuilder(host => host.UseSetting("WorkspaceLimits:MaxStorageBytes", "5"));
        using var reconnected = Client(key);
        using var blocked = await Upload(reconnected, "new.txt", "text/plain", "a"u8.ToArray());
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var info = await reconnected.GetFromJsonAsync<JsonElement>($"{Docs}/{id}");
        Assert.Equal("existing.txt", info.GetProperty("fileName").GetString());
        Assert.True(info.GetProperty("fileSizeBytes").GetInt64() > 5);
        (await reconnected.DeleteAsync($"{Docs}/{id}")).EnsureSuccessStatusCode();
        using var first = await Upload(reconnected, "a.txt", "text/plain", "ab"u8.ToArray());
        using var second = await Upload(reconnected, "b.txt", "text/plain", "cde"u8.ToArray());
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        using var overflow = await Upload(reconnected, "extra.txt", "text/plain", "f"u8.ToArray(), Docs);
        Assert.Equal(HttpStatusCode.Conflict, overflow.StatusCode);
        (await reconnected.DeleteAsync(first.Headers.Location)).EnsureSuccessStatusCode();
        (await reconnected.DeleteAsync(second.Headers.Location)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Legacy_summary_is_requested_once_in_its_workspace_and_survives_restart()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var owner = await Owner("Existing workspace");
        using var app = await Application(owner);
        using var otherOwner = await Owner("Other workspace");
        using var stranger = await Application(otherOwner);
        var tenant = (await owner.GetFromJsonAsync<JsonElement>("/api/v1/usage")).GetProperty("id").GetGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.BindTenant(tenant);
        var doc = new Document("old.txt", "text/plain", 12, new string('d', 64)) { TenantId = tenant };
        doc.MarkAsProcessing();
        doc.MarkAsCompleted(1);
        db.Documents.Add(doc);
        db.DocumentChunks.Add(new DocumentChunk(doc.Id, 0, 4, "Legacy terms", 2,
            Enumerable.Repeat(1f, DocumentChunk.Dimensions).ToArray()));
        await db.SaveChangesAsync();
        var calls = 0;
        model.SummaryReply = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult("""{"Subject":{"Source":1,"Text":"Saved overview"},"Detail":{"Source":0,"Text":""}}""");
        };
        model.DocumentReply = _ => ["""{"Subject":{"Source":1,"Text":"Preview"},"Detail":{"Source":0,"Text":""}}"""];
        async Task<ChatResponseDto> Overview(HttpClient client, string question)
        {
            using var response = await client.PostAsJsonAsync("/api/v1/chat/ask",
                new { question, documentId = doc.Id }, timeout.Token);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<ChatResponseDto>())!;
        }
        const string question = "Summarize this document";
        Assert.Empty((await Overview(stranger, question)).Citations);
        Assert.False(await db.DocumentSummaries.AnyAsync());
        await Task.WhenAll(Overview(app, question), Overview(app, question));
        while (!await db.DocumentSummaries.AnyAsync(s => s.Content != null, timeout.Token))
            await Task.Delay(50, timeout.Token);
        Assert.Equal(1, await db.DocumentSummaries.CountAsync());
        Assert.Equal(1, calls);

        // Reopen the same database through a new API host and a different cache key.
        var credential = app.DefaultRequestHeaders.Authorization;
        await factory.DisposeAsync();
        factory = CreateFactory();
        using var reconnected = Client(credential!.Parameter!);
        var result = await Overview(reconnected, "what is this pdf about?");
        Assert.Equal("Saved overview [Source: old.txt, Page 4]", result.Answer);
        Assert.Equal(doc.Id, Assert.Single(result.Citations).DocumentId);
        using var foreign = Client(stranger.DefaultRequestHeaders.Authorization!.Parameter!);
        Assert.Empty((await Overview(foreign, "what is this pdf about?")).Citations);
        Assert.Equal(1, calls);
        using var deleted = await reconnected.DeleteAsync($"{Docs}/{doc.Id}");
        deleted.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Workspace_fallback_is_scoped_to_app_and_keeps_the_static_file_policy()
    {
        var root = Path.Combine(fixture.StorageRoot, "test-webroot");
        Directory.CreateDirectory(Path.Combine(root, "app"));
        const string html = "<!doctype html><title>Workspace</title>";
        await File.WriteAllTextAsync(Path.Combine(root, "app", "index.html"), html);
        await using var enabled = factory.WithWebHostBuilder(host => host.UseWebRoot(root));
        using var client = enabled.CreateClient();
        foreach (var path in new[] { "/app/", "/app/documents", "/app/chat?document=example" })
        {
            using var response = await client.GetAsync(path);
            response.EnsureSuccessStatusCode();
            Assert.Equal(html, await response.Content.ReadAsStringAsync());
            var policy = response.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("default-src 'self'", policy);
            Assert.DoesNotContain("unsafe-inline", policy);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
        foreach (var path in new[] { "/app/missing.js", "/api/v1/missing", "/developer/missing" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Docs)).StatusCode);
        await using var disabled = fixture.CreateApi(model.Endpoint).WithWebHostBuilder(host => host.UseWebRoot(root));
        using var demo = disabled.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await demo.GetAsync("/app/chat")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await demo.GetAsync("/app/index.html")).StatusCode);
    }

    [Fact]
    public async Task Dashboard_and_swagger_authorization_follow_the_access_mode()
    {
        using var client = factory.CreateClient();
        using var page = await client.GetAsync("/developer");
        page.EnsureSuccessStatusCode();
        Assert.Contains("Manage API access", await page.Content.ReadAsStringAsync());
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("Bearer", await client.GetStringAsync("/swagger/v1/swagger.json"));
        await using var demo = fixture.CreateApi(model.Endpoint);
        using var local = demo.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await local.GetAsync("/developer/index.html")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await local.GetAsync(Docs)).StatusCode);
        local.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", admin);
        Assert.Equal(HttpStatusCode.Unauthorized, (await local.GetAsync(Docs)).StatusCode);
    }

    [Fact]
    public async Task Signup_limits_parallel_requests_and_issues_isolated_owner_keys()
    {
        const string path = "/api/v1/signup";
        using var browser = factory.CreateClient();
        var name = new { name = "Shared display name" };
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync(path, name)).StatusCode);
        browser.DefaultRequestHeaders.Add("X-DocuMind-Signup", "create");
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync(path, new { name = " " })).StatusCode);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => browser.PostAsJsonAsync(path, name)));
        var accepted = attempts.Where(r => r.StatusCode == HttpStatusCode.Created).ToArray();
        Assert.Equal(2, accepted.Length);
        Assert.All(accepted, r => Assert.True(r.Headers.CacheControl?.NoStore));
        Assert.All(attempts.Except(accepted), r =>
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, r.StatusCode);
            Assert.NotNull(r.Headers.RetryAfter);
        });
        var first = await accepted[0].Content.ReadFromJsonAsync<JsonElement>();
        var second = await accepted[1].Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual(first.GetProperty("id").GetGuid(), second.GetProperty("id").GetGuid());
        var token = first.GetProperty("ownerToken").GetString()!;
        Assert.StartsWith("dm_owner_", token);
        using var owner = Client(token);
        using var other = Client(second.GetProperty("ownerToken").GetString()!);
        using var app = await Application(owner);
        Assert.Equal(HttpStatusCode.OK, (await app.GetAsync(Docs)).StatusCode);
        Assert.Empty((await other.GetFromJsonAsync<JsonElement[]>(Keys))!);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync("/api/v1/developers", name)).StatusCode);
        await using var demo = fixture.CreateApi(model.Endpoint);
        using var disabled = demo.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await disabled.PostAsJsonAsync(path, name)).StatusCode);
    }

    [Fact]
    public async Task Browser_sessions_survive_reload_and_end_on_logout_rotation_or_revocation()
    {
        using var owner = await Owner("browser");
        var key = await Create(owner, Keys, "swagger");
        using var browser = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), HandleCookies = false
        });
        const string ownerPath = "/api/v1/session/owner";
        const string appPath = "/api/v1/session/application";
        var token = owner.DefaultRequestHeaders.Authorization!.Parameter!;
        var appKey = key.GetProperty("apiKey").GetString()!;
        async Task<HttpResponseMessage> Send(string path, string? role, HttpMethod method,
            string? cookie = null, string? bearer = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (cookie != null) request.Headers.Add("Cookie", cookie);
            if (role != null) request.Headers.Add("X-DocuMind-Session", role);
            if (bearer != null) request.Headers.Authorization = new("Bearer", bearer);
            return await browser.SendAsync(request);
        }
        async Task<string> Login(string path, string role, string credential)
        {
            using var result = await Send(path, role, HttpMethod.Post, bearer: credential);
            Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
            var header = Assert.Single(result.Headers.GetValues("Set-Cookie"));
            Assert.StartsWith("__Host-dm_" + role + "=", header);
            foreach (var value in new[] { "httponly", "secure", "samesite=strict", "max-age=", "path=/" })
                Assert.Contains(value, header.ToLowerInvariant());
            Assert.DoesNotContain(credential, header);
            return header.Split(';')[0];
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(ownerPath, "owner", HttpMethod.Post, bearer: appKey)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(appPath, "application", HttpMethod.Post, bearer: token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(ownerPath, "owner", HttpMethod.Post, bearer: admin)).StatusCode);
        var ownerCookie = await Login(ownerPath, "owner", token);
        var appCookie = await Login(appPath, "application", appKey);
        var both = ownerCookie + "; " + appCookie;
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Keys, null, HttpMethod.Get, both)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(ownerPath, null, HttpMethod.Delete, both)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(Keys, "application", HttpMethod.Get, both)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Keys, "owner", HttpMethod.Get, both, "invalid")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(ownerPath, "owner", HttpMethod.Post, both)).StatusCode);
        for (var reload = 0; reload < 2; reload++)
        {
            Assert.Equal(HttpStatusCode.OK, (await Send(Keys, "owner", HttpMethod.Get, both)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Send(Docs, "application", HttpMethod.Get, both)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await Send(ownerPath, "owner", HttpMethod.Delete, both)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Keys, "owner", HttpMethod.Get, both)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(appPath, "application", HttpMethod.Get, both)).StatusCode);
        (await owner.DeleteAsync(Keys + "/" + key.GetProperty("id").GetGuid())).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Docs, "application", HttpMethod.Get, both)).StatusCode);

        var fresh = await Login(ownerPath, "owner", token);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DocuMind.Infrastructure.Persistence.ApplicationDbContext>();
        var session = await db.BrowserSessions.FindAsync(DocuMind.API.DeveloperAccess.Hash(fresh.Split('=')[1]));
        Assert.NotNull(session);
        session.ExpiresAtUtc = DateTime.UtcNow.AddDays(1);
        await db.SaveChangesAsync();
        using var renewed = await Send(ownerPath, "owner", HttpMethod.Get, fresh);
        Assert.Equal(HttpStatusCode.NoContent, renewed.StatusCode);
        Assert.Contains("max-age=", renewed.Headers.GetValues("Set-Cookie").Single());
        await db.Entry(session).ReloadAsync();
        Assert.True(session.ExpiresAtUtc > DateTime.UtcNow.AddDays(360));
        var hash = DocuMind.API.DeveloperAccess.Hash(token);
        var developer = db.Developers.Single(d => d.OwnerTokenHash == hash);
        db.Entry(developer).Property(d => d.OwnerTokenHash).CurrentValue = new string('f', 64);
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Keys, "owner", HttpMethod.Get, fresh)).StatusCode);
    }

    [Fact]
    public async Task Credentials_are_role_bound_and_only_the_owner_can_revoke_a_key()
    {
        using var anon = factory.CreateClient();
        using var invalid = Client("dm_key_invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await invalid.GetAsync(Docs)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/api/chat/ask", new { question = "Hi" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/api/v1/developers", new { name = "x" })).StatusCode);
        using var owner = await Owner("A");
        using var other = await Owner("B");
        var key = await Create(owner, Keys, "prod");
        using var app = Client(key.GetProperty("apiKey").GetString()!);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync(Docs)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.GetAsync(Keys)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.PostAsJsonAsync("/api/v1/developers", new { name = "x" })).StatusCode);
        var listing = await owner.GetStringAsync(Keys);
        Assert.Contains("prod", listing);
        Assert.DoesNotContain("dm_key_", listing);
        Assert.DoesNotContain("tokenHash", listing);
        Assert.Empty((await other.GetFromJsonAsync<JsonElement[]>(Keys))!);
        var path = $"{Keys}/{key.GetProperty("id").GetGuid()}";
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.GetAsync(Docs)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("/api/documents")).StatusCode);
    }

    private static async Task<Guid> Add(HttpClient client, string fileName)
    {
        using var response = await Upload(client, fileName, "text/plain", "Payment within 30 days"u8.ToArray(), Docs);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.EndsWith($"{Docs}/{id}", response.Headers.Location!.ToString());
        return id;
    }

    [Fact]
    public async Task Failed_upload_can_be_reprocessed_once_in_its_workspace_with_the_same_id()
    {
        using var owner = await Owner("Recovery");
        using var other = await Owner("Isolated");
        using var app = await Application(owner);
        using var stranger = await Application(other);
        model.EmbeddingStatus = attempt => attempt switch { 1 => 400, 2 => 503, _ => 200 };
        var id = await Add(app, "recover.txt");
        var url = $"{Docs}/{id}";
        var retry = url + "/reprocess";
        async Task<JsonElement> WaitAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (true)
            {
                var item = await app.GetFromJsonAsync<JsonElement>(url, timeout.Token);
                if (item.GetProperty("status").GetString() is "Failed" or "Completed") return item;
                await Task.Delay(75, timeout.Token);
            }
        }

        Assert.Equal("Failed", (await WaitAsync()).GetProperty("status").GetString());
        Assert.Equal(1, model.EmbeddingCalls);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync(retry, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsync(retry, null)).StatusCode);
        var attempts = await Task.WhenAll(app.PostAsync(retry, null), app.PostAsync(retry, null));
        Assert.Equal(url, Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.Accepted).Headers.Location?.ToString());
        Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.Conflict);
        var result = await WaitAsync();
        Assert.Equal("Completed", result.GetProperty("status").GetString());
        Assert.Equal(id, result.GetProperty("id").GetGuid());
        Assert.Equal(1, result.GetProperty("totalChunks").GetInt32());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("errorMessage").ValueKind);
        Assert.Equal(3, model.EmbeddingCalls);
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync(retry, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await app.DeleteAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.PostAsync(retry, null)).StatusCode);
    }

    [Fact]
    public async Task Duplicate_checks_retrieval_and_deletes_are_isolated_even_with_the_same_file()
    {
        using var first = await Owner("First");
        using var second = await Owner("Second");
        using var a = await Application(first);
        using var b = await Application(second);
        var id = await Add(a, "one.txt");
        var workspace = await first.GetFromJsonAsync<JsonElement>("/api/v1/usage");
        b.DefaultRequestHeaders.Add("X-Tenant-Id", workspace.GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync($"{Docs}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync($"/api/documents/{id}")).StatusCode);
        Assert.Equal(0, (await b.GetFromJsonAsync<JsonElement>(Docs)).GetProperty("total").GetInt32());
        var other = await Add(b, "two.txt");
        Assert.NotEqual(id, other);
        using var duplicate = await Upload(a, "copy.txt", "text/plain", "Payment within 30 days"u8.ToArray());
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var (client, document) in new[] { (a, id), (b, other) })
        {
            while (true)
            {
                var item = await client.GetFromJsonAsync<JsonElement>($"{Docs}/{document}", timeout.Token);
                if (item.GetProperty("status").GetString() == "Completed") break;
                await Task.Delay(100, timeout.Token);
            }
        }

        model.DocumentReply = request =>
        {
            Assert.Equal(1, request.GetProperty("excerpts").GetArrayLength());
            return ["[1] Payment within 30 days."];
        };
        foreach (var (client, expected) in new[] { (a, id), (b, other), (b, other) })
        {
            using var reply = await client.PostAsJsonAsync("/api/v1/chat/ask", new { question = "When is payment due?" });
            reply.EnsureSuccessStatusCode();
            var answer = await reply.Content.ReadFromJsonAsync<ChatResponseDto>();
            Assert.Equal(expected, Assert.Single(answer!.Citations).DocumentId);
        }
        Assert.Equal(2, model.ChatCalls);
        using var stream = await b.PostAsJsonAsync("/api/chat/stream", new { question = "What is this?", documentId = id });
        stream.EnsureSuccessStatusCode();
        var events = await stream.Content.ReadAsStringAsync();
        Assert.DoesNotContain(id.ToString(), events);
        Assert.Contains("general_ai", events);
        await using var local = fixture.CreateApi(model.Endpoint);
        using var sandbox = local.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await sandbox.GetAsync($"{Docs}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"{Docs}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await b.DeleteAsync($"{Docs}/{other}")).StatusCode);
    }

    [Fact]
    public async Task Concurrent_requests_across_versions_and_keys_share_one_daily_limit()
    {
        dailyLimit = "20";
        using var first = await Owner("Limited");
        using var second = await Owner("Fresh");
        using var a = await Application(first);
        using var b = await Application(first);
        using var c = await Application(second);
        var results = await Task.WhenAll(Enumerable.Range(0, 25)
            .Select(i => i % 2 == 0 ? a.GetAsync(Docs) : b.GetAsync("/api/documents")));
        Assert.Equal(20, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(5, results.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
        using var denied = await b.PostAsJsonAsync("/api/v1/chat/stream", new { question = "Hi" });
        Assert.Equal(HttpStatusCode.TooManyRequests, denied.StatusCode);
        Assert.NotNull(denied.Headers.RetryAfter);
        var usage = await first.GetFromJsonAsync<JsonElement>("/api/v1/usage");
        Assert.Equal(20, usage.GetProperty("requests").GetInt32());
        Assert.Equal(20, usage.GetProperty("dailyLimit").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync(Docs)).StatusCode);
    }
}
