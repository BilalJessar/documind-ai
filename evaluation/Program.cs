using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure;
using DocuMind.Infrastructure.AI;
using DocuMind.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

// Run from evaluation/ against the dedicated loopback Compose project only.
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var corpus = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText("corpus.json"))!;
var questions = JsonSerializer.Deserialize<EvaluationCase[]>(File.ReadAllText("questions.json"), json)!;
using var api = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
{
    BaseAddress = new Uri("http://127.0.0.1:15081/api/v1/"),
    Timeout = TimeSpan.FromMinutes(4)
};

// A new tenant gives each run an empty search scope and a fresh Redis key space.
api.DefaultRequestHeaders.Authorization = new("Bearer", Required("DOCUMIND_ADMIN_TOKEN"));
var workspace = await Post("developers", new { name = "Synthetic evaluation" });
api.DefaultRequestHeaders.Authorization = new("Bearer", workspace.GetProperty("ownerToken").GetString());
var key = await Post("keys", new { name = "Evaluation" });
api.DefaultRequestHeaders.Authorization = new("Bearer", key.GetProperty("apiKey").GetString());

var connection = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Port = 15433, Database = "documind",
    Username = "documind_user", Password = Required("DOCUMIND_DB_PASSWORD")
};
var options = new AiOptions { OllamaEndpoint = new Uri("http://127.0.0.1:11435") };
await using var services = new ServiceCollection().AddLogging()
    .AddPersistence(connection.ConnectionString).AddDocumentAI(options, "../.local/eval/uploads")
    .BuildServiceProvider(validateScopes: true);
await using var scope = services.CreateAsyncScope();
var provider = scope.ServiceProvider;
var db = provider.GetRequiredService<ApplicationDbContext>();
db.BindTenant(workspace.GetProperty("id").GetGuid());
var embeddings = provider.GetRequiredService<IEmbeddingGenerator>();
var store = provider.GetRequiredService<IVectorStore>();

var ids = new Dictionary<string, Guid>();
foreach (var (file, pages) in corpus)
{
    using var form = new MultipartFormDataContent();
    form.Add(new StringContent(string.Join('\f', pages), Encoding.UTF8, "text/plain"), "file", file);
    using var upload = await api.PostAsync("documents", form);
    upload.EnsureSuccessStatusCode();
    var id = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    ids.Add(file, id);
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    while (true)
    {
        var item = await api.GetFromJsonAsync<JsonElement>($"documents/{id}", timeout.Token);
        var status = item.GetProperty("status").GetString();
        if (status == "Completed") break;
        if (status == "Failed") throw new InvalidOperationException($"Ingestion failed for {file}.");
        await Task.Delay(1000, timeout.Token);
    }
    Console.WriteLine($"Indexed {file}");
}

// Catch a misconfigured database or tenant before recording misleading misses.
if (!ids.Values.ToHashSet().SetEquals(db.Documents.Select(d => d.Id)))
    throw new InvalidDataException("Search scope does not match the uploaded corpus.");

// Record only corpus references. A mismatched ID must never count as a hit.
object Source(CitationDto c)
{
    if (!ids.TryGetValue(c.FileName, out var expected) || c.DocumentId != expected)
        throw new InvalidDataException("Unexpected source outside the evaluation corpus.");
    return new { file = c.FileName, page = c.PageNumber };
}

using var output = new StreamWriter(new FileStream(args.Single(), FileMode.CreateNew)) { AutoFlush = true };
var window = Stopwatch.StartNew();
var sent = 0;
foreach (var item in questions)
{
    // Respect the 20 requests/minute chat limit without counting the pause as latency.
    if (sent == 20)
    {
        var pause = TimeSpan.FromSeconds(61) - window.Elapsed;
        if (pause > TimeSpan.Zero) await Task.Delay(pause);
        window.Restart();
        sent = 0;
    }
    sent++;
    Guid? documentId = item.Scoped ? ids[item.File!] : null;
    var start = Stopwatch.GetTimestamp();
    var reply = await Post("chat/ask", new { question = item.Question, documentId });
    var milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    // Independently replay the real search after timing the API. The response
    // includes only sources used in the answer, not every retrieved passage.
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    var vector = (await embeddings.GenerateAsync([item.Question], timeout.Token)).Single();
    var hits = await store.SearchAsync(vector, item.Question, documentId, timeout.Token);
    var citations = reply.GetProperty("citations").Deserialize<CitationDto[]>(json)!;
    output.WriteLine(JsonSerializer.Serialize(new
    {
        question = item.Question, milliseconds, hits = hits.Select(Source),
        citations = citations.Select(Source), answerSource = reply.GetProperty("answerSource"),
        answer = reply.GetProperty("answer")
    }, json));
    Console.WriteLine($"{milliseconds,8:F0} ms  {item.Question}");
}

async Task<JsonElement> Post(string path, object body)
{
    using var response = await api.PostAsJsonAsync(path, body);
    response.EnsureSuccessStatusCode();
    return await response.Content.ReadFromJsonAsync<JsonElement>();
}

static string Required(string name) => Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Missing {name}. Use the evaluation script.");

record EvaluationCase(string Question, string? File, bool Scoped);
