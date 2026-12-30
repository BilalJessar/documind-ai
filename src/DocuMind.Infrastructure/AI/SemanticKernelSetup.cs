using System.ClientModel;
using System.ClientModel.Primitives;
using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.SemanticKernel;
using OpenAI;

namespace DocuMind.Infrastructure.AI;

public static class SemanticKernelSetup
{
    public static IServiceCollection AddDocumentAI(this IServiceCollection services,
        AiOptions options, string storageRoot)
    {
        options.Validate();
        services.AddSingleton(options);

        var endpoint = new Uri(options.OllamaEndpoint, "/v1");
        // On a CPU-only host, replaying a slow prompt can exhaust the proxy's 240s window.
        var local = new OpenAIClient(new ApiKeyCredential("ollama"), new OpenAIClientOptions
        {
            Endpoint = endpoint,
            RetryPolicy = new ClientRetryPolicy(0),
            NetworkTimeout = TimeSpan.FromMinutes(3)
        });
        var cloud = options.Mode != "Ollama";
        var chat = cloud
            ? new OpenAIClient(new ApiKeyCredential(options.ApiKey!),
                new OpenAIClientOptions { Endpoint = options.CloudEndpoint })
            : local;

        // Keep document and query embeddings in the same vector space when switching chat models.
        var kernel = services.AddKernel();
        // One retry layer per embedding request. Do not replay completed batches or streamed chat.
        var embeddings = new OpenAIClient(new ApiKeyCredential("ollama"), new OpenAIClientOptions
        {
            Endpoint = endpoint,
            RetryPolicy = new ClientRetryPolicy(2),
            NetworkTimeout = TimeSpan.FromMinutes(2)
        });
        services.AddSingleton(embeddings.GetEmbeddingClient(options.EmbeddingModel).AsIEmbeddingGenerator());
        kernel.AddOpenAIChatCompletion(cloud ? options.CloudChatModel! : options.ChatModel, chat);

        services.AddDocumentIngestion<SemanticKernelEmbeddings>(storageRoot);
        // Selecting a cloud chat provider alone must not send every upload to it.
        if (!cloud || options.EnableCloudSummaries)
            services.AddHostedService<SummaryWorker>();
        services.AddScoped<IVectorStore, VectorStoreRepository>();
        services.AddHttpClient<IDiagramClient, KrokiDiagramClient>(client =>
            client.BaseAddress = new Uri("https://kroki.io/"))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .AddStandardResilienceHandler();
        return services;
    }
}
