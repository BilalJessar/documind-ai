using System.Net;
using System.Text;
using DocuMind.Infrastructure.AI;

namespace DocuMind.UnitTests;

public class AiTests
{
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
