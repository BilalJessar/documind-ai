using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.DocumentProcessing;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using static DocuMind.IntegrationTests.ApiTestHelpers;

namespace DocuMind.IntegrationTests;

[Collection("PostgreSQL")]
public class ChatApiTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Ingestion_and_both_chat_routes_use_the_configured_model_protocol()
    {
        await using var model = new TestModelServer();
        await model.StartAsync();
        await using var factory = fixture.CreateApi(model.Endpoint);
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        model.Installed = ["nomic-embed-text:latest"];
        var missingModel = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, missingModel.StatusCode);
        var report = await missingModel.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Unhealthy", report.GetProperty("checks").GetProperty("ollama").GetString());
        model.Installed = ["llama3.2:latest"];
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health")).StatusCode);
        model.Installed = ["nomic-embed-text:latest", "llama3.2:latest"];
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        var swagger = await client.GetStringAsync("/swagger/v1/swagger.json");
        Assert.Contains("/api/documents", swagger);
        Assert.Contains("multipart/form-data", swagger);
        var pdf = new PdfDocumentBuilder();
        var font = pdf.AddStandard14Font(Standard14Font.Helvetica);
        pdf.AddPage(300, 300);
        pdf.AddPage(300, 300).AddText("Payment within 30 days", 12, new PdfPoint(20, 200), font);
        var bytes = pdf.Build();
        var upload = await Upload(client, "contract.pdf", "application/pdf", bytes);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var location = upload.Headers.Location!;
        var id = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.EndsWith(id.ToString(), location.ToString());
        var duplicate = await Upload(client, "copy.pdf", "application/pdf", bytes);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(id, (await duplicate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("documentId").GetGuid());
        var list = await client.GetFromJsonAsync<JsonElement>("/api/documents?page=1&pageSize=1");
        Assert.Equal(id, list.GetProperty("items")[0].GetProperty("id").GetGuid());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string? status;
        do
        {
            await Task.Delay(100, timeout.Token);
            var item = await client.GetFromJsonAsync<JsonElement>(location, timeout.Token);
            status = item.GetProperty("status").GetString();
        } while (status is "Pending" or "Processing");
        Assert.Equal("Completed", status);

        var request = new { question = "When is payment due?", documentId = id };
        var reply = await client.PostAsJsonAsync("/api/chat/ask", request);
        reply.EnsureSuccessStatusCode();
        var answer = await reply.Content.ReadFromJsonAsync<ChatResponseDto>();
        Assert.Equal("Payment within 30 days. [Source: contract.pdf, Page 2]", answer!.Answer);
        Assert.Equal(id, Assert.Single(answer.Citations).DocumentId);
        Assert.Equal("document", answer.AnswerSource);
        var cached = await client.PostAsJsonAsync("/api/chat/ask", new { question = " When  is payment due? ", documentId = id });
        Assert.Equal(answer.Answer, (await cached.Content.ReadFromJsonAsync<ChatResponseDto>())!.Answer);
        Assert.Equal(1, model.ChatCalls);

        var stream = await client.PostAsJsonAsync("/api/chat/stream", request);
        stream.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
        var events = (await stream.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("event: [CITATIONS]\ndata: ", events[^1]);
        Assert.Contains(id.ToString(), events[^1]);
        Assert.True(events.Length >= 3);
        var tokens = events[..^1].Select(e => JsonSerializer.Deserialize<JsonElement>(e.Split("data: ", 2)[1])).ToList();
        Assert.All(tokens, t => Assert.Equal("document", t.GetProperty("answerSource").GetString()));
        Assert.Equal(answer.Answer, string.Concat(tokens.Select(t => t.GetProperty("text").GetString())));

        var invalidSource = await client.PostAsJsonAsync("/api/chat/ask", new { question = "Another question?", documentId = id });
        var rejected = await invalidSource.Content.ReadFromJsonAsync<ChatResponseDto>();
        Assert.Empty(rejected!.Citations);
        Assert.Equal("general_ai", rejected.AnswerSource);
        Assert.DoesNotContain("Invented claim", rejected.Answer);
        Assert.StartsWith("General AI (not from your uploaded documents)", rejected.Answer);
        var noHits = await client.PostAsJsonAsync("/api/chat/ask", new { question = "Unknown?", documentId = Guid.NewGuid() });
        Assert.Empty((await noHits.Content.ReadFromJsonAsync<ChatResponseDto>())!.Citations);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/chat/diagram", request)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/chat/ask", new { question = " " })).StatusCode);
        Assert.Equal(3, model.ChatCalls);
        Assert.Equal(2, model.GeneralCalls);

        var overview = new { question = "what is this pdf about?", documentId = id };
        var summary = await client.PostAsJsonAsync("/api/chat/ask", overview);
        summary.EnsureSuccessStatusCode();
        var result = await summary.Content.ReadFromJsonAsync<ChatResponseDto>();
        var reference = Assert.Single(result!.Citations);
        Assert.Equal(id, reference.DocumentId);
        Assert.Equal(0d, reference.SimilarityScore);
        Assert.Equal("Payment terms. [Source: contract.pdf, Page 2]", result.Answer);
        var streamed = await client.PostAsJsonAsync("/api/chat/stream", overview);
        var content = await streamed.Content.ReadAsStringAsync();
        Assert.Contains("event: [CITATIONS]", content);
        Assert.Contains(id.ToString(), content);
        var unscoped = await client.PostAsJsonAsync("/api/chat/ask", new { question = "Give me the gist in your own words" });
        var gist = await unscoped.Content.ReadFromJsonAsync<ChatResponseDto>();
        Assert.Equal(id, Assert.Single(gist!.Citations).DocumentId);
        Assert.Equal(result.Answer, gist.Answer);
        Assert.Equal(6, model.ChatCalls);

        var unrelated = new { question = "What is the capital of Japan?", documentId = id };
        var general = await client.PostAsJsonAsync("/api/chat/ask", unrelated);
        var wire = await general.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("general_ai", wire.GetProperty("answerSource").GetString());
        var generalText = wire.GetProperty("answer").GetString();
        Assert.Contains("not from your uploaded documents", generalText);
        Assert.EndsWith("Tokyo.", generalText);
        Assert.Empty(wire.GetProperty("citations").EnumerateArray());
        // General answers must run the model again, even when a document ID is supplied.
        var repeated = await client.PostAsJsonAsync("/api/chat/ask", unrelated);
        repeated.EnsureSuccessStatusCode();
        Assert.Equal(4, model.GeneralCalls);
        var streamGeneral = await client.PostAsJsonAsync("/api/chat/stream", unrelated);
        var sse = await streamGeneral.Content.ReadAsStringAsync();
        Assert.Contains("\"answerSource\":\"general_ai\"", sse);
        Assert.EndsWith("event: [CITATIONS]\ndata: []\n\n", sse);
        Assert.DoesNotContain("contract.pdf", sse);
        foreach (var question in new[] { "Who signed the contract?", "Missing detail?" })
        {
            var missing = await client.PostAsJsonAsync("/api/chat/ask", new { question, documentId = id });
            var fallback = await missing.Content.ReadFromJsonAsync<ChatResponseDto>();
            Assert.Equal("general_ai", fallback!.AnswerSource);
            Assert.DoesNotContain("Unsupported answer", fallback.Answer);
        }
        var path = services.GetRequiredService<DocumentStorage>().PathFor(id);
        Assert.True(File.Exists(path));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(location)).StatusCode);
        Assert.False(File.Exists(path));
        Assert.False(await db.DocumentChunks.AnyAsync(c => c.DocumentId == id));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(location)).StatusCode);
        var deleted = await client.PostAsJsonAsync("/api/chat/ask", request);
        var afterDelete = await deleted.Content.ReadFromJsonAsync<ChatResponseDto>();
        Assert.Empty(afterDelete!.Citations);
        Assert.Equal("general_ai", afterDelete.AnswerSource);
        Assert.Equal(8, model.GeneralCalls);

        var empty = await client.PostAsJsonAsync("/api/chat/ask", new { question = "Unclear" });
        var clarification = await empty.Content.ReadFromJsonAsync<ChatResponseDto>();
        Assert.Empty(clarification!.Citations);
        Assert.Equal("General AI (not from your uploaded documents)\n\nCould you clarify your question?", clarification.Answer);
    }

    [Fact]
    public async Task Rejects_invalid_files_and_limits_chat_without_limiting_document_requests()
    {
        await using var factory = fixture.CreateApi("http://127.0.0.1:1");
        using var client = factory.CreateClient();
        var invalid = await Upload(client, "fake.pdf", "application/pdf", "bad data"u8.ToArray());
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("application/problem+json", invalid.Content.Headers.ContentType?.MediaType);
        var big = await Upload(client, "big.txt", "text/plain", new byte[25 * 1024 * 1024 + 1]);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        var oversized = await Upload(client, "oversized.txt", "text/plain", new byte[26 * 1024 * 1024]);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        Assert.True(oversized.Headers.Contains("X-Correlation-ID"));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/documents?page=0")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health")).StatusCode);

        for (var i = 0; i < 20; i++)
        {
            using var result = await client.PostAsJsonAsync("/api/chat/ask", new { question = "" });
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        }
        var limited = await client.PostAsJsonAsync("/api/chat/stream", new { question = "test" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        Assert.True(limited.Headers.Contains("X-Correlation-ID"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/documents")).StatusCode);
    }
}
