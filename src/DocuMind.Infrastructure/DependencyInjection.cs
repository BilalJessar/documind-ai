using DocuMind.Application.Abstractions;
using DocuMind.Application.Documents;
using DocuMind.Infrastructure.AI;
using DocuMind.Infrastructure.DocumentProcessing;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocuMind.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddPersistence(this IServiceCollection services, string connectionString)
    {
        return services.AddDbContext<ApplicationDbContext>(options =>
            options.UseNpgsql(connectionString, postgres => postgres.UseVector()));
    }

    public static IServiceCollection AddDocumentIngestion<TGenerator>(
        this IServiceCollection services, string storageRoot)
        where TGenerator : class, IEmbeddingGenerator
    {
        services.AddSingleton(new DocumentStorage(storageRoot));
        services.TryAddSingleton<WorkspaceLimits>();
        services.AddSingleton<InferenceActivity>();
        services.AddSingleton<IIngestionQueue, IngestionQueue>();
        services.AddScoped<IDocumentService, DocumentService>();
        services.AddSingleton<ITextExtractor, PdfPigTextExtractor>();
        services.AddSingleton<ITextExtractor, DocxTextExtractor>();
        services.AddSingleton<ITextExtractor, TxtTextExtractor>();
        services.AddSingleton<ITextChunker, RecursiveTokenChunker>();
        services.AddScoped<IEmbeddingGenerator, TGenerator>();
        services.AddScoped<DocumentIngestor>();
        return services.AddHostedService<IngestionBackgroundWorker>();
    }
}
