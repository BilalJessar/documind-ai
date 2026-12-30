using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace DocuMind.IntegrationTests;

// Real HTTP and Semantic Kernel connectors with deterministic local model responses.
internal sealed class TestModelServer : IAsyncDisposable
{
    private readonly WebApplication model;
    private int chatCalls;
    private int generalCalls;
    private int embeddingCalls;

    public int ChatCalls => Volatile.Read(ref chatCalls);
    public int GeneralCalls => Volatile.Read(ref generalCalls);
    public int EmbeddingCalls => Volatile.Read(ref embeddingCalls);
    public Func<int, int>? EmbeddingStatus { get; set; }
    public string[] Installed { get; set; } = ["nomic-embed-text:latest", "llama3.2:latest"];
    public Func<JsonElement, string[]>? DocumentReply { get; set; }
    public Func<JsonElement, CancellationToken, Task<string>>? SummaryReply { get; set; }
    public Task? ContinueAfterFirstPart { get; set; }
    public string Endpoint => model.Urls.Single();

    public TestModelServer()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        model = builder.Build();
        model.MapGet("/api/tags", () => Results.Ok(new { models = Installed.Select(name => new { name }) }));
        model.MapPost("/v1/embeddings", (JsonElement body) =>
        {
            Assert.Equal("nomic-embed-text", body.GetProperty("model").GetString());
            var attempt = Interlocked.Increment(ref embeddingCalls);
            if (EmbeddingStatus?.Invoke(attempt) is >= 400 and var status)
                return Results.StatusCode(status);
            var input = body.GetProperty("input");
            string[] texts = input.ValueKind == JsonValueKind.Array
                ? input.EnumerateArray().Select(x => x.GetString()!).ToArray() : [input.GetString()!];
            var encode = body.TryGetProperty("encoding_format", out var format) && format.GetString() == "base64";
            var data = texts.Select((text, index) =>
            {
                var vector = new float[768];
                // Simulate semantic proximity to topic, conversation and detail concepts.
                var axis = texts.Length == 3 ? index + 1 : text switch
                {
                    "Give me the gist in your own words" or "what is this pdf about?" => 1,
                    "What is the capital of Japan?" => 2,
                    "Who signed the contract?" => 3,
                    _ => 0
                };
                vector[axis] = 1;
                object embedding = encode ? Convert.ToBase64String(
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(vector.AsSpan())) : vector;
                return new { @object = "embedding", index, embedding };
            }).ToArray();
            return Results.Json(new
            {
                @object = "list", model = "nomic-embed-text", data,
                usage = new { prompt_tokens = 10, total_tokens = 10 }
            });
        });
        model.MapPost("/v1/chat/completions", async (HttpContext http, JsonElement body) =>
        {
            Assert.Equal("llama3.2", body.GetProperty("model").GetString());
            Assert.True(body.GetProperty("stream").GetBoolean());
            var history = body.GetProperty("messages");
            Assert.Equal(2, history.GetArrayLength());
            var prompt = history[1].GetProperty("content").GetString()!;
            http.Response.ContentType = "text/event-stream";
            string[] parts;
            if (prompt.StartsWith("{\"task\":", StringComparison.Ordinal))
            {
                // Separate background inference from the existing interactive chat counters.
                using var request = JsonDocument.Parse(prompt);
                Assert.Equal("json_schema", body.GetProperty("response_format").GetProperty("type").GetString());
                if (SummaryReply is null)
                {
                    http.Response.StatusCode = 503;
                    return;
                }
                parts = [await SummaryReply(request.RootElement, http.RequestAborted)];
            }
            else if (!prompt.StartsWith('{'))
            {
                Interlocked.Increment(ref generalCalls);
                Assert.DoesNotContain("Payment within 30 days", history.ToString());
                Assert.DoesNotContain("contract.pdf", history.ToString());
                parts = prompt switch
                {
                    "What is the capital of Japan?" => ["To", "kyo."],
                    "Unclear" => [" ", "\n"],
                    _ => ["Please clarify."]
                };
            }
            else
            {
                Interlocked.Increment(ref chatCalls);
                if (DocumentReply is null) Assert.Contains("Payment within 30 days", prompt);
                if (DocumentReply is not null)
                {
                    using var request = JsonDocument.Parse(prompt);
                    parts = DocumentReply(request.RootElement);
                }
                else if (body.TryGetProperty("response_format", out var format))
                {
                    Assert.Equal("json_schema", format.GetProperty("type").GetString());
                    var detail = prompt.Contains("gist")
                        ? "\"Detail\":{\"Source\":1,\"Text\":\"-ups and routing of inquiries.\"}}"
                        : "\"Detail\":{\"Source\":9,\"Text\":\"Invalid reference.\"}}";
                    parts = ["{\"Subject\":{\"Source\":1,", "\"Text\":\"Payment terms.\"},", detail];
                }
                else
                {
                    parts = prompt.Contains("Another question?") ? ["[9] Invented claim"]
                        : prompt.Contains("Missing detail?") ? ["[", "0] Unsupported answer"]
                        : ["[", "1] Payment ", "within 30 days.", "\n[9] Invalid reference"];
                }
            }
            var gate = ContinueAfterFirstPart;
            foreach (var part in parts)
            {
                var payload = new
                {
                    id = "chat-1", @object = "chat.completion.chunk", created = 1730000000, model = "llama3.2",
                    choices = new[] { new { index = 0, delta = new { content = part } } }
                };
                await http.Response.WriteAsync($"data: {JsonSerializer.Serialize(payload)}\n\n");
                if (gate is not null)
                {
                    await http.Response.Body.FlushAsync(http.RequestAborted);
                    await gate.WaitAsync(http.RequestAborted);
                    gate = null;
                }
            }
            await http.Response.WriteAsync("data: [DONE]\n\n");
        });
    }

    public Task StartAsync() => model.StartAsync();
    public ValueTask DisposeAsync() => model.DisposeAsync();
}
