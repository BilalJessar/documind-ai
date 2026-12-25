using System.ClientModel;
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

        var local = new OpenAIClient(new ApiKeyCredential("ollama"),
            new OpenAIClientOptions { Endpoint = new Uri(options.OllamaEndpoint, "/v1") });
        var cloud = options.Mode != "Ollama";
        var chat = cloud
            ? new OpenAIClient(new ApiKeyCredential(options.ApiKey!),
                new OpenAIClientOptions { Endpoint = options.CloudEndpoint })
            : local;

        // Keep document and query embeddings in the same vector space when switching chat models.
        var kernel = services.AddKernel();
        services.AddSingleton(local.GetEmbeddingClient(options.EmbeddingModel).AsIEmbeddingGenerator());
        kernel.AddOpenAIChatCompletion(cloud ? options.CloudChatModel! : options.ChatModel, chat);

        services.AddDocumentIngestion<SemanticKernelEmbeddings>(storageRoot);
        services.AddScoped<IVectorStore, VectorStoreRepository>();
        services.AddScoped<IRagService, RagOrchestrator>();
        services.AddHttpClient<IDiagramClient, KrokiDiagramClient>(client =>
            client.BaseAddress = new Uri("https://kroki.io/"))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .AddStandardResilienceHandler();
        return services;
    }
}
