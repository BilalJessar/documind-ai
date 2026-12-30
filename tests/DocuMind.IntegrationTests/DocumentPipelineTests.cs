using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.DocumentProcessing;
using DocuMind.Infrastructure.Persistence;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using static DocuMind.IntegrationTests.ApiTestHelpers;

namespace DocuMind.IntegrationTests;

[Collection("PostgreSQL")]
public class DocumentPipelineTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly TestModelServer _model = new();
    private readonly List<Guid> _uploads = [];
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _model.StartAsync();
        _factory = fixture.CreateApi(_model.Endpoint);
        _client = _factory.CreateClient();
        // Echo only the excerpts that retrieval actually sent to the model.
        _model.DocumentReply = request => request.GetProperty("excerpts").EnumerateArray()
            .Select(e => $"[{e.GetProperty("source")}] {e.GetProperty("text").GetString()!.Trim()}\n")
            .ToArray();
    }

    public async Task DisposeAsync()
    {
        try
        {
            foreach (var id in _uploads)
            {
                using var response = await _client.DeleteAsync($"/api/documents/{id}");
                response.EnsureSuccessStatusCode();
            }
        }
        finally
        {
            _client.Dispose();
            await _factory.DisposeAsync();
            await _model.DisposeAsync();
        }
    }

    private async Task<JsonElement> WaitForProcessing(Guid id, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            var item = await _client.GetFromJsonAsync<JsonElement>($"/api/documents/{id}", timeout.Token);
            var status = item.GetProperty("status").GetString();
            if (status is not ("Pending" or "Processing"))
            {
                Assert.Equal(expected, status);
                return item;
            }
            await Task.Delay(50, timeout.Token);
        }
    }

    private async Task<Guid> Add(string name, byte[] bytes, string expected = "Completed")
    {
        using var response = await Upload(_client, name, "application/octet-stream", bytes);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        _uploads.Add(id);
        await WaitForProcessing(id, expected);
        return id;
    }

    private static async Task<ChatResponseDto> Ask(HttpClient client, string question, Guid? id = null)
    {
        using var response = await client.PostAsJsonAsync("/api/chat/ask", new { question, documentId = id });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ChatResponseDto>())!;
    }

    [Theory]
    [InlineData("/api/chat/ask")]
    [InlineData("/api/chat/stream")]
    public async Task Oversized_questions_are_rejected_before_any_model_calls(string path)
    {
        using var response = await _client.PostAsJsonAsync(path, new { question = new string('x', 4001) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.Contains("X-Correlation-ID"));
        Assert.Equal(0, _model.EmbeddingCalls + _model.ChatCalls + _model.GeneralCalls);
    }

    [Fact]
    public async Task Invalid_uploads_leave_no_records_or_files()
    {
        var before = await _client.GetFromJsonAsync<JsonElement>("/api/documents");
        var files = Directory.GetFiles(fixture.StorageRoot).Order().ToArray();
        using var empty = await Upload(_client, "empty.txt", "text/plain", []);
        using var mismatch = await Upload(_client, "report.txt", "application/pdf", "terms"u8.ToArray());
        using var missing = await _client.PostAsync("/api/documents", new MultipartFormDataContent());
        Assert.All(new[] { empty, mismatch, missing }, response =>
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode));
        var after = await _client.GetFromJsonAsync<JsonElement>("/api/documents");
        Assert.Equal(before.GetProperty("total").GetInt32(), after.GetProperty("total").GetInt32());
        Assert.Equal(files, Directory.GetFiles(fixture.StorageRoot).Order().ToArray());
        Assert.Equal(0, _model.EmbeddingCalls);
    }

    [Theory]
    [InlineData("txt")]
    [InlineData("docx")]
    public async Task Upload_preserves_page_numbers_and_citations_through_retrieval(string extension)
    {
        const string first = "Supplier approval";
        const string second = "Returns within 14 days";
        byte[] contents;
        if (extension == "txt")
            contents = Encoding.UTF8.GetBytes(first + "\f" + second);
        else
        {
            using var input = new MemoryStream();
            using (var doc = WordprocessingDocument.Create(input, WordprocessingDocumentType.Document))
            {
                doc.AddMainDocumentPart().Document = new Document(new Body(new Paragraph(
                    new Run(new Text(first), new Break { Type = BreakValues.Page }, new Text(second)))));
            }
            contents = input.ToArray();
        }

        var id = await Add($"policy.{extension}", contents);
        var answer = await Ask(_client, "List the policy terms", id);
        Assert.Collection(answer.Citations,
            c => { Assert.Equal(1, c.PageNumber); Assert.Equal(first, c.Snippet.Trim()); },
            c => { Assert.Equal(2, c.PageNumber); Assert.Equal(second, c.Snippet.Trim()); });
        Assert.All(answer.Citations, c => Assert.Equal(id, c.DocumentId));
        Assert.Contains($"{second} [Source: policy.{extension}, Page 2]", answer.Answer);
    }

    [Fact]
    public async Task Uncited_answers_can_recover_only_a_close_unique_source_paragraph()
    {
        const string question = "Within how many days is payment due after receiving the invoice?";
        const string clause = "Payment is due within 45 days after receiving\nthe invoice.";
        var id = await Add("terms.txt", Encoding.UTF8.GetBytes("Terms\n\n" + clause));
        _model.DocumentReply = _ => ["[0] Unsupported guess of 30 days"];
        var answer = await Ask(_client, question, id);
        Assert.Contains("Payment is due within 45 days after receiving the invoice.", answer.Answer);
        Assert.DoesNotContain("30 days", answer.Answer);
        Assert.Equal(1, Assert.Single(answer.Citations).PageNumber);

        foreach (var unsupported in new[] { "Missing detail?", "Is payment due within 5 days after receiving the invoice?" })
        {
            var fallback = await Ask(_client, unsupported, id);
            Assert.Equal("general_ai", fallback.AnswerSource);
            Assert.Empty(fallback.Citations);
        }
        var ambiguous = await Add("conflicting.txt", Encoding.UTF8.GetBytes(clause + "\n\n" + clause.Replace("45", "60")));
        Assert.Empty((await Ask(_client, question, ambiguous)).Citations);
    }

    [Fact]
    public async Task Persistent_embedding_failure_stops_after_three_attempts()
    {
        _model.EmbeddingStatus = _ => 503;
        var id = await Add("unavailable.txt", "Temporary service outage"u8.ToArray(), "Failed");
        var result = await WaitForProcessing(id, "Failed");
        Assert.Equal(3, _model.EmbeddingCalls);
        Assert.Equal(0, result.GetProperty("totalChunks").GetInt32());
    }

    [Fact]
    public async Task Small_embedding_requests_preserve_order_across_batches()
    {
        await using var factory = _factory.WithWebHostBuilder(host =>
            host.UseSetting("AIProvider:EmbeddingBatchSize", "1"));
        await using var scope = factory.Services.CreateAsyncScope();
        var generator = scope.ServiceProvider.GetRequiredService<IEmbeddingGenerator>();
        var vectors = await generator.GenerateAsync(
            ["What is the capital of Japan?", "what is this pdf about?", "Who signed the contract?"], CancellationToken.None);
        Assert.Equal(3, _model.EmbeddingCalls);
        Assert.Equal(new[] { 2, 1, 3 }, vectors.Select(v => Array.IndexOf(v, 1f)));
    }

    [Fact]
    public async Task Blank_pdf_fails_without_exposing_chunks_and_worker_processes_next_file()
    {
        var pdf = new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
        pdf.AddPage(300, 300);
        var failed = await Add("empty.pdf", pdf.Build(), "Failed");
        var item = await _client.GetFromJsonAsync<JsonElement>($"/api/documents/{failed}");
        Assert.Equal(0, item.GetProperty("totalChunks").GetInt32());
        Assert.Contains("OCR", item.GetProperty("errorMessage").GetString());
        var fallback = await Ask(_client, "Can you read the file?", failed);
        Assert.Equal("general_ai", fallback.AnswerSource);
        Assert.Empty(fallback.Citations);
        Assert.Equal(0, _model.EmbeddingCalls);
        Assert.Equal(0, _model.ChatCalls);

        var good = await Add("policy.txt", "Returns within 7 days"u8.ToArray());
        var answer = await Ask(_client, "What is the return period?");
        Assert.Equal(good, Assert.Single(answer.Citations).DocumentId);
    }

    [Fact]
    public async Task Concurrent_identical_uploads_publish_one_document_and_one_file()
    {
        var before = Directory.GetFiles(fixture.StorageRoot);
        var bytes = "One copy of the policy"u8.ToArray();
        var attempts = await Task.WhenAll(
            Upload(_client, "first.txt", "text/plain", bytes),
            Upload(_client, "second.txt", "text/plain", bytes));
        using var accepted = Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.Accepted);
        var id = (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        _uploads.Add(id);
        using var conflict = Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(id, (await conflict.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("documentId").GetGuid());
        await WaitForProcessing(id, "Completed");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(1, await db.DocumentChunks.CountAsync(c => c.DocumentId == id));
        Assert.Equal(1, _model.EmbeddingCalls);
        var storage = scope.ServiceProvider.GetRequiredService<DocumentStorage>();
        Assert.Equal(storage.PathFor(id), Assert.Single(Directory.GetFiles(fixture.StorageRoot).Except(before)));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(storage.PathFor(id)));
    }

    [Fact]
    public async Task Redis_hit_on_a_second_api_instance_skips_both_model_calls()
    {
        var id = await Add("rules.txt", "Invoices due in 21 days"u8.ToArray());
        var original = await Ask(_client, "When is payment due?", id);
        Assert.Single(original.Citations);
        Assert.Equal(1, _model.ChatCalls);
        var calls = _model.EmbeddingCalls;

        // The second host has a separate service provider and shares only external storage.
        await using var second = fixture.CreateApi(_model.Endpoint);
        using var other = second.CreateClient();
        var repeat = await Ask(other, "  When   is payment due?  ", id);
        Assert.Equal(original.Answer, repeat.Answer);
        Assert.Equal(original.Citations.ToArray(), repeat.Citations.ToArray());
        Assert.Equal(calls, _model.EmbeddingCalls);
        Assert.Equal(1, _model.ChatCalls);
        Assert.Equal(0, _model.GeneralCalls);
    }

    [Fact]
    public async Task Cited_answers_have_a_bounded_ttl_and_are_recomputed_after_expiry()
    {
        const string question = "What is the cancellation period?";
        var id = await Add("notice.txt", "Cancellation within 5 days"u8.ToArray());
        var connection = _factory.Services.GetRequiredService<IConnectionMultiplexer>();
        var cache = connection.GetDatabase();
        var server = connection.GetServer(Assert.Single(connection.GetEndPoints()));
        // The fixture is a disposable Redis container. Identify only the key written by this test.
        var before = new HashSet<RedisKey>();
        await foreach (var key in server.KeysAsync(cache.Database)) before.Add(key);
        var original = await Ask(_client, question, id);
        var added = new List<RedisKey>();
        await foreach (var key in server.KeysAsync(cache.Database))
            if (!before.Contains(key)) added.Add(key);
        var entry = Assert.Single(added);
        var ttl = await cache.KeyTimeToLiveAsync(entry);
        Assert.NotNull(ttl);
        Assert.InRange(ttl.Value, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));

        Assert.True(await cache.KeyExpireAsync(entry, TimeSpan.Zero));
        Assert.False(await cache.KeyExistsAsync(entry));
        var regenerated = await Ask(_client, question, id);
        Assert.Equal(original.Answer, regenerated.Answer);
        Assert.Equal(2, _model.ChatCalls);
        Assert.True(await cache.KeyExistsAsync(entry));
    }

    [Fact]
    public async Task Cache_distinguishes_documents_and_tracks_changes_to_the_search_scope()
    {
        const string question = "What is the deadline?";
        var a = await Add("first.txt", "First deadline is Monday"u8.ToArray());
        Assert.Equal(a, Assert.Single((await Ask(_client, question)).Citations).DocumentId);
        var b = await Add("second.txt", "Second deadline is Friday"u8.ToArray());
        var both = await Ask(_client, question);
        Assert.Equal(2, both.Citations.Count);
        Assert.Contains(both.Citations, c => c.DocumentId == a);
        Assert.Contains(both.Citations, c => c.DocumentId == b);

        var first = await Ask(_client, question, a);
        var second = await Ask(_client, question, b);
        Assert.Equal(a, Assert.Single(first.Citations).DocumentId);
        Assert.Equal(b, Assert.Single(second.Citations).DocumentId);
        Assert.DoesNotContain("Friday", first.Answer);
        Assert.DoesNotContain("Monday", second.Answer);
        Assert.Equal(4, _model.ChatCalls);

        using var removed = await _client.DeleteAsync($"/api/documents/{a}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        _uploads.Remove(a);
        var remaining = await Ask(_client, question);
        Assert.Equal(b, Assert.Single(remaining.Citations).DocumentId);
        Assert.DoesNotContain("Monday", remaining.Answer);
        var deleted = await Ask(_client, question, a);
        Assert.Equal("general_ai", deleted.AnswerSource);
        Assert.Empty(deleted.Citations);
        Assert.DoesNotContain("Monday", deleted.Answer);
    }

    [Fact]
    public async Task Whole_document_summary_maps_every_chunk_and_reuses_the_reduced_sources()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pages = Enumerable.Range(1, 10).Select(i => new string('x', 220) + $" End of page {i}").ToArray();
        var mapped = new List<string>();
        var reductions = 0;
        _model.SummaryReply = async (request, token) =>
        {
            started.TrySetResult();
            await resume.Task.WaitAsync(token);
            var texts = request.GetProperty("excerpts").EnumerateArray()
                .Select(e => e.GetProperty("text").GetString()!).ToArray();
            if (request.GetProperty("task").GetString() == "map")
            {
                Assert.InRange(texts.Length, 1, 3);
                mapped.AddRange(texts);
                texts = texts.Select(s => s.TrimStart('x', ' ')).ToArray();
            }
            else
            {
                Assert.InRange(texts.Length, 2, 6);
                reductions++;
            }
            return JsonSerializer.Serialize(new
            {
                Subject = new { Source = 1, Text = texts[0] },
                Detail = new { Source = texts.Length, Text = texts[^1] }
            });
        };
        _model.DocumentReply = _ =>
            ["""{"Subject":{"Source":1,"Text":"Preview"},"Detail":{"Source":0,"Text":""}}"""];
        var id = await Add("long.txt", Encoding.UTF8.GetBytes(string.Join('\f', pages)));
        const string question = "Summarize this document";
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            // A blocked map call must not occupy the ingestion reader.
            var other = await Add("other.txt", "New upload"u8.ToArray()).WaitAsync(timeout.Token);
            using var removed = await _client.DeleteAsync($"/api/documents/{other}");
            removed.EnsureSuccessStatusCode();
            _uploads.Remove(other);
            Assert.Contains("Preview", (await Ask(_client, question, id)).Answer);
        }
        finally { resume.TrySetResult(); }

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        while (!await db.DocumentSummaries.AnyAsync(s => s.DocumentId == id && s.Content != null, timeout.Token))
            await Task.Delay(50, timeout.Token);
        Assert.Equal(pages, mapped);
        Assert.True(reductions > 1);
        var result = await Ask(_client, question, id);
        Assert.DoesNotContain("Preview", result.Answer);
        Assert.Contains("End of page 10 [Source: long.txt, Page 10]", result.Answer);
        Assert.Equal(new[] { 1, 5, 10 }, result.Citations.Select(c => c.PageNumber));
        Assert.Equal(pages[^1], result.Citations[^1].Snippet);
        using var stream = await _client.PostAsJsonAsync("/api/v1/chat/stream",
            new { question = "what is this pdf about?", documentId = id });
        var events = await stream.Content.ReadAsStringAsync();
        Assert.Contains("End of page 10", events);
        Assert.Contains("event: [CITATIONS]", events);
        Assert.Equal(1, _model.ChatCalls);
        using var deleted = await _client.DeleteAsync($"/api/documents/{id}");
        deleted.EnsureSuccessStatusCode();
        _uploads.Remove(id);
        Assert.False(await db.DocumentSummaries.IgnoreQueryFilters().AnyAsync(s => s.DocumentId == id));
    }

    [Fact]
    public async Task Interrupted_summary_restarts_without_reingesting_the_completed_document()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _model.SummaryReply = async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "";
        };
        var id = await Add("resume.txt", "Resume this summary"u8.ToArray());
        await started.Task.WaitAsync(timeout.Token);
        _client.Dispose();
        await _factory.DisposeAsync();
        _model.SummaryReply = (_, _) => Task.FromResult(
            """{"Subject":{"Source":1,"Text":"Recovered. Second fact."},"Detail":{"Source":1,"Text":"Recovered."}}""");
        _factory = fixture.CreateApi(_model.Endpoint);
        _client = _factory.CreateClient();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        while (!await db.DocumentSummaries.AnyAsync(s => s.DocumentId == id && s.Content != null, timeout.Token))
            await Task.Delay(50, timeout.Token);
        Assert.Equal(1, _model.EmbeddingCalls);
        Assert.Equal(1, await db.DocumentChunks.CountAsync(c => c.DocumentId == id));
        var result = await Ask(_client, "Summarize this document", id);
        Assert.Equal("Recovered. Second fact. [Source: resume.txt, Page 1]", result.Answer);
    }

    [Fact]
    public async Task Deleting_a_document_mid_summary_never_recreates_it_or_its_digest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _model.SummaryReply = async (_, token) =>
        {
            started.TrySetResult();
            await resume.Task.WaitAsync(token);
            return """{"Subject":{"Source":1,"Text":"Done"},"Detail":{"Source":0,"Text":""}}""";
        };
        var id = await Add("temporary.txt", "Temporary"u8.ToArray());
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            using var deleted = await _client.DeleteAsync($"/api/documents/{id}");
            deleted.EnsureSuccessStatusCode();
            _uploads.Remove(id);
        }
        finally { resume.TrySetResult(); }

        // Completing the next job proves that the original publish attempt has finished.
        var next = await Add("after.txt", "After delete"u8.ToArray());
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        while (!await db.DocumentSummaries.AnyAsync(s => s.DocumentId == next && s.Content != null, timeout.Token))
            await Task.Delay(50, timeout.Token);
        Assert.False(await db.DocumentSummaries.IgnoreQueryFilters().AnyAsync(s => s.DocumentId == id));
        Assert.False(await db.Documents.AnyAsync(d => d.Id == id));
    }

    [Fact]
    public async Task Invalid_summary_does_not_fail_ingestion_or_block_the_next_document()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        _model.SummaryReply = (request, _) => Task.FromResult(
            request.GetProperty("excerpts")[0].GetProperty("text").GetString() == "First"
                ? """{"Subject":{"Source":9,"Text":"Invented"},"Detail":{"Source":0,"Text":""}}"""
                : """{"Subject":{"Source":1,"Text":"Next"},"Detail":{"Source":0,"Text":""}}""");
        var failed = await Add("first.txt", "First"u8.ToArray());
        var next = await Add("next.txt", "Next"u8.ToArray());
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        while (!await db.DocumentSummaries.AnyAsync(s => s.DocumentId == next && s.Content != null, timeout.Token))
            await Task.Delay(50, timeout.Token);
        var row = await db.DocumentSummaries.SingleAsync(s => s.DocumentId == failed);
        Assert.Null(row.Content);
        Assert.Equal(1, row.Attempts);
        Assert.True(row.NextAttemptUtc > DateTime.UtcNow);
        await WaitForProcessing(failed, "Completed");
    }

    [Fact]
    public async Task Cited_lists_keep_their_labels_and_source_pages_across_token_boundaries()
    {
        var id = await Add("list.txt", "Alpha\fBeta"u8.ToArray());
        const string reply = "  - [2] Beta\r\n* [1] Alpha\n•[2] Beta\n12. [1] Alpha\n2) [1] Alpha\n(3) [2] Beta";
        _model.DocumentReply = _ => reply.Select(c => c.ToString()).ToArray();

        var answer = await Ask(_client, "Show the list", id);
        Assert.Equal("document", answer.AnswerSource);
        Assert.Equal("- Beta [Source: list.txt, Page 2]\n* Alpha [Source: list.txt, Page 1]\n" +
            "• Beta [Source: list.txt, Page 2]\n12. Alpha [Source: list.txt, Page 1]\n" +
            "2) Alpha [Source: list.txt, Page 1]\n(3) Beta [Source: list.txt, Page 2]", answer.Answer);
        Assert.Equal(new[] { 2, 1 }, answer.Citations.Select(c => c.PageNumber));
        Assert.All(answer.Citations, c => Assert.Equal(id, c.DocumentId));
    }

    [Fact]
    public async Task Cited_lists_never_treat_a_list_number_or_late_marker_as_a_source()
    {
        var id = await Add("list.txt", "Alpha"u8.ToArray());
        _model.DocumentReply = _ =>
        [
            "1. No source\n- [0] Unknown\n* [", "2] Missing\n• [1", "0] Invalid\n",
            "1) Claim [1]\n- [1]   \n+ [", "1", "\n] Broken\n[1] Alpha\rNo source"
        ];
        var answer = await Ask(_client, "Show the list", id);
        Assert.Equal("Alpha [Source: list.txt, Page 1]", answer.Answer);
        Assert.Equal(id, Assert.Single(answer.Citations).DocumentId);

        _model.DocumentReply = _ => ["1. Missing\n- [0] Invalid\n2) [1]   "];
        var fallback = await Ask(_client, "Other items?", id);
        Assert.Equal("general_ai", fallback.AnswerSource);
        Assert.Empty(fallback.Citations);
        Assert.DoesNotContain("Invalid", fallback.Answer);
    }

    [Fact]
    public async Task Cited_lists_stream_only_valid_lines_and_one_final_citation_event()
    {
        var id = await Add("list.txt", "Alpha and Beta"u8.ToArray());
        _model.DocumentReply = _ => ["1", ". [", "1", "] Al", "pha\r", "\n- Unsupported\n+ [1", "] Beta"];
        using var response = await _client.PostAsJsonAsync("/api/v1/chat/stream",
            new { question = "Show the list", documentId = id });
        response.EnsureSuccessStatusCode();
        var events = (await response.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var text = new StringBuilder();
        const string token = "event: token\ndata: ";
        foreach (var item in events[..^1])
        {
            Assert.StartsWith(token, item);
            var part = JsonSerializer.Deserialize<JsonElement>(item[token.Length..]);
            Assert.Equal("document", part.GetProperty("answerSource").GetString());
            text.Append(part.GetProperty("text").GetString());
        }
        Assert.Equal("1. Alpha [Source: list.txt, Page 1]\n+ Beta [Source: list.txt, Page 1]", text.ToString());
        const string marker = "event: [CITATIONS]\ndata: ";
        Assert.StartsWith(marker, events[^1]);
        var citations = JsonSerializer.Deserialize<JsonElement[]>(events[^1][marker.Length..]);
        Assert.Equal(id, Assert.Single(citations!).GetProperty("documentId").GetGuid());
    }

    [Fact]
    public async Task Streaming_flushes_a_token_before_completion_and_ends_with_unique_valid_sources()
    {
        var id = await Add("terms.txt", "First clause and second clause"u8.ToArray());
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _model.ContinueAfterFirstPart = resume.Task;
        _model.DocumentReply = _ => ["[1] First", " clause\n[9] Invalid\n[", "1] Second clause"];
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream")
        {
            Content = JsonContent.Create(new { question = "Show the clauses", documentId = id })
        };
        // A buffered response would deadlock here until the timeout. No CPU speed threshold.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
            Assert.Equal("event: token", await reader.ReadLineAsync(timeout.Token));
            var data = await reader.ReadLineAsync(timeout.Token);
            Assert.StartsWith("data: ", data);
            var token = JsonSerializer.Deserialize<JsonElement>(data![6..]);
            Assert.Equal("First", token.GetProperty("text").GetString());
            Assert.Equal("document", token.GetProperty("answerSource").GetString());
            resume.SetResult();

            var tail = await reader.ReadToEndAsync(timeout.Token);
            Assert.DoesNotContain("Invalid", tail);
            Assert.Contains("Second clause", tail);
            var events = tail.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
            const string marker = "event: [CITATIONS]\ndata: ";
            Assert.Single(events, e => e.StartsWith(marker, StringComparison.Ordinal));
            Assert.StartsWith(marker, events[^1]);
            var citations = JsonSerializer.Deserialize<CitationDto[]>(events[^1][marker.Length..],
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal(id, Assert.Single(citations!).DocumentId);
        }
        finally { resume.TrySetResult(); }
    }
}
