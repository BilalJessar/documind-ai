namespace DocuMind.Infrastructure.AI;

public sealed class AiOptions
{
    public string Mode { get; init; } = "Ollama";
    public Uri OllamaEndpoint { get; init; } = new("http://localhost:11434");
    public string EmbeddingModel { get; init; } = "nomic-embed-text";
    public int EmbeddingBatchSize { get; init; } = 10;
    public string ChatModel { get; init; } = "llama3.2";
    public Uri CloudEndpoint { get; init; } = new("https://generativelanguage.googleapis.com/v1beta/openai/");
    public string? CloudChatModel { get; init; }
    public string? ApiKey { get; init; }
    public double MaxDistance { get; init; } = 0.45;
    public int TopK { get; init; } = 5;
    public bool EnableDiagrams { get; init; }
    public bool EnableCloudSummaries { get; init; }

    public void Validate()
    {
        if (EmbeddingBatchSize is < 1 or > 10)
            throw new InvalidOperationException("EmbeddingBatchSize must be between 1 and 10.");
        if (Mode is not ("Ollama" or "GeminiFreeTier" or "OpenAICompatible"))
            throw new InvalidOperationException("Unsupported AIProvider mode.");
        if (!OllamaEndpoint.IsAbsoluteUri || OllamaEndpoint.Scheme is not ("http" or "https")
            || string.IsNullOrWhiteSpace(EmbeddingModel) || string.IsNullOrWhiteSpace(ChatModel))
            throw new InvalidOperationException("Configure an Ollama server URL and model names.");
        if (Mode != "Ollama" && (!CloudEndpoint.IsAbsoluteUri || CloudEndpoint.Scheme != "https"
            || string.IsNullOrWhiteSpace(CloudChatModel) || string.IsNullOrWhiteSpace(ApiKey)))
            throw new InvalidOperationException("Cloud chat requires HTTPS, CloudChatModel and ApiKey.");
        if (TopK is < 1 or > 5 || !double.IsFinite(MaxDistance) || MaxDistance is <= 0 or > 2)
            throw new InvalidOperationException("TopK must be 1–5 and MaxDistance must be in (0, 2].");
    }
}
