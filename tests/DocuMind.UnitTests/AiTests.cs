using System.Net;
using System.Text;
using DocuMind.Infrastructure.AI;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.UnitTests;

public class AiTests
{
    [Theory]
    [InlineData("Ollama", false, true)]
    [InlineData("OpenAICompatible", false, false)]
    [InlineData("GeminiFreeTier", false, false)]
    [InlineData("OpenAICompatible", true, true)]
    public void Background_summaries_require_separate_consent_for_cloud_providers(
        string mode, bool optIn, bool expected)
    {
        var services = new ServiceCollection().AddDocumentAI(new AiOptions
        {
            Mode = mode, CloudChatModel = "test", ApiKey = "test", EnableCloudSummaries = optIn
        }, Path.GetTempPath());

        Assert.Equal(expected, services.Any(s => s.ImplementationType == typeof(SummaryWorker)));
    }

    [Fact]
    public async Task Summary_waits_for_all_foreground_requests_and_can_be_cancelled()
    {
        var activity = new InferenceActivity();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task pending;
        using (activity.BeginForeground())
        {
            using (activity.BeginForeground())
                pending = activity.WaitForIdleAsync(timeout.Token);
            // Allow the quiet period for the inner request to pass.
            await Task.Delay(TimeSpan.FromSeconds(3), timeout.Token);
            Assert.False(pending.IsCompleted);

            using var shutdown = new CancellationTokenSource();
            var waiting = activity.WaitForIdleAsync(shutdown.Token);
            Assert.False(waiting.IsCompleted);
            shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        await pending;
    }

    [Fact]
    public void Cloud_mode_requires_explicit_configuration()
    {
        new AiOptions().Validate();
        Assert.Throws<InvalidOperationException>(() => new AiOptions { EmbeddingBatchSize = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AiOptions { EmbeddingBatchSize = 11 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AiOptions { Mode = "GeminiFreeTier" }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AiOptions
        {
            Mode = "OpenAICompatible", CloudChatModel = "test", ApiKey = "test",
            CloudEndpoint = new Uri("http://example.org/")
        }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AiOptions { TopK = 6 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AiOptions { MaxDistance = double.NaN }.Validate());
    }

    [Fact]
    public async Task Diagram_calls_are_opt_in_and_exclude_file_names_and_markup()
    {
        var handler = new DiagramHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://kroki.io/") };
        var off = new KrokiDiagramClient(http, new AiOptions());
        await Assert.ThrowsAsync<InvalidOperationException>(() => off.RenderAsync("private", default));
        Assert.Null(handler.Body);
        var on = new KrokiDiagramClient(http, new AiOptions { EnableDiagrams = true });
        var svg = await on.RenderAsync("Review [Source: private.docx, Page 1]\nApprove <test> [Source: private.docx, Page 2]", default);
        Assert.Equal("<svg/>", Encoding.UTF8.GetString(svg));
        Assert.Contains("n0 --> n1", handler.Body);
        Assert.DoesNotContain("private.docx", handler.Body);
        Assert.DoesNotContain("<test>", handler.Body);
    }

    private sealed class DiagramHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Assert.Equal("/mermaid/svg", request.RequestUri!.AbsolutePath);
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<svg/>", Encoding.UTF8, "image/svg+xml")
            };
        }
    }
}
