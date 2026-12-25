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
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.IntegrationTests;

[Collection("PostgreSQL")]
public class ChatApiTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Ingestion_and_both_chat_routes_use_the_configured_model_protocol()
    {
        // Run the actual connectors against a loopback model double. No model downloads or cloud calls.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var model = builder.Build();
        var chatCalls = 0;
        var embeddingCalls = 0;
        model.MapPost("/v1/embeddings", (JsonElement body) =>
        {
            Interlocked.Increment(ref embeddingCalls);
            Assert.Equal("nomic-embed-text", body.GetProperty("model").GetString());
            var vector = new float[768];
            vector[0] = 1;
            var bytes = new byte[768 * sizeof(float)];
            Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
            object embedding = body.TryGetProperty("encoding_format", out var format) && format.GetString() == "base64"
                ? Convert.ToBase64String(bytes) : vector;
            return Results.Json(new
            {
                @object = "list", model = "nomic-embed-text",
                data = new[] { new { @object = "embedding", index = 0, embedding } },
                usage = new { prompt_tokens = 10, total_tokens = 10 }
            });
        });
        model.MapPost("/v1/chat/completions", async (HttpContext http, JsonElement body) =>
        {
            var call = Interlocked.Increment(ref chatCalls);
            Assert.Equal("llama3.2", body.GetProperty("model").GetString());
            Assert.True(body.GetProperty("stream").GetBoolean());
            Assert.Contains("Payment within 30 days", body.GetProperty("messages")[1].GetProperty("content").GetString());
            http.Response.ContentType = "text/event-stream";
            var parts = call == 3 ? new[] { "[9] Invented claim" }
                : new[] { "[", "1] Payment ", "within 30 days.", "\n[9] Invalid reference" };
            foreach (var part in parts)
            {
                var payload = new
                {
                    id = "chat-1", @object = "chat.completion.chunk", created = 1730000000, model = "llama3.2",
                    choices = new[] { new { index = 0, delta = new { content = part } } }
                };
                await http.Response.WriteAsync($"data: {JsonSerializer.Serialize(payload)}\n\n");
            }
            await http.Response.WriteAsync("data: [DONE]\n\n");
        });
        await model.StartAsync();

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:DefaultConnection", fixture.ConnectionString);
            host.UseSetting("StorageRoot", fixture.StorageRoot);
            host.UseSetting("AIProvider:Mode", "Ollama");
            host.UseSetting("AIProvider:OllamaEndpoint", model.Urls.Single());
            host.UseSetting("AIProvider:EnableDiagrams", "false");
        });
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var bytes = Encoding.UTF8.GetBytes("\fPayment within 30 days");
        // Ingest a single page so the mock endpoint only needs a single vector.
        var document = new Document("contract.txt", "text/plain", bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)));
        await File.WriteAllBytesAsync(services.GetRequiredService<DocumentStorage>().PathFor(document.Id), bytes);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        await services.GetRequiredService<IIngestionQueue>().EnqueueAsync(document.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        do
        {
            await Task.Delay(100, timeout.Token);
            await db.Entry(document).ReloadAsync(timeout.Token);
        } while (document.Status is DocumentStatus.Pending or DocumentStatus.Processing);
        Assert.Equal(DocumentStatus.Completed, document.Status);

        var request = new { question = "When is payment due?", documentId = document.Id };
        var reply = await client.PostAsJsonAsync("/api/chat/ask", request);
        reply.EnsureSuccessStatusCode();
        var answer = await reply.Content.ReadFromJsonAsync<ChatResponseDto>();
        Assert.Equal("Payment within 30 days. [Source: contract.txt, Page 2]", answer!.Answer);
        Assert.Equal(document.Id, Assert.Single(answer.Citations).DocumentId);

        var stream = await client.PostAsJsonAsync("/api/chat/stream", request);
        stream.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
        var events = (await stream.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("event: [CITATIONS]\ndata: ", events[^1]);
        Assert.Contains(document.Id.ToString(), events[^1]);
        Assert.True(events.Length >= 3);
        var tokens = events[..^1].Select(e => JsonSerializer.Deserialize<JsonElement>(e.Split("data: ", 2)[1])
            .GetProperty("text").GetString());
        Assert.Equal(answer.Answer, string.Concat(tokens));

        var invalidSource = await client.PostAsJsonAsync("/api/chat/ask", request);
        var rejected = await invalidSource.Content.ReadFromJsonAsync<ChatResponseDto>();
        Assert.Empty(rejected!.Citations);
        Assert.Contains("cannot find", rejected.Answer);
        var noHits = await client.PostAsJsonAsync("/api/chat/ask", new { question = "Unknown?", documentId = Guid.NewGuid() });
        Assert.Empty((await noHits.Content.ReadFromJsonAsync<ChatResponseDto>())!.Citations);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/chat/diagram", request)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/chat/ask", new { question = " " })).StatusCode);
        Assert.Equal(3, chatCalls);
        Assert.Equal(5, embeddingCalls);
        db.Documents.Remove(document);
        await db.SaveChangesAsync();
    }
}
