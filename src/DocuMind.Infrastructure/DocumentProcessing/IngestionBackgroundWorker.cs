using DocuMind.Application.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class IngestionBackgroundWorker(
    IIngestionQueue queue,
    IServiceScopeFactory scopes,
    ILogger<IngestionBackgroundWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var id in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var ingestor = scope.ServiceProvider.GetRequiredService<DocumentIngestor>();
                await ingestor.ProcessAsync(id, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                logger.LogError(error, "Ingestion failed for document {DocumentId}", id);
            }
        }
    }
}
