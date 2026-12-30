using DocuMind.Application.Abstractions;
using DocuMind.Domain.Enums;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class IngestionBackgroundWorker(
    IIngestionQueue queue,
    IServiceScopeFactory scopes,
    WorkspaceLimits limits,
    ILogger<IngestionBackgroundWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            // Run once, before reading new uploads. Only a single API instance may
            // assume that all Processing rows belong to an interrupted worker.
            var pending = await RecoverAsync(stoppingToken);
            // The sole reader must not fill its own bounded channel. Process the
            // snapshot directly. A queued copy will fail the ingestor's Pending check.
            foreach (var id in pending)
                await ProcessAsync(id, stoppingToken);

            await foreach (var id in queue.ReadAllAsync(stoppingToken))
                await ProcessAsync(id, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The next startup will pick up unfinished documents.
        }
    }

    private async Task<Guid[]> RecoverAsync(CancellationToken token)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            // Startup has no HTTP tenant. Limit cross-workspace access to recovery.
            var documents = db.Documents.IgnoreQueryFilters();
            var interrupted = documents.Where(d => d.Status == DocumentStatus.Processing);
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await db.DocumentChunks.IgnoreQueryFilters()
                .Where(c => interrupted.Any(d => d.Id == c.DocumentId))
                .ExecuteDeleteAsync(token);
            // Only an interrupted attempt consumes another retry. Pending work can
            // wait across many restarts without ever reaching the single reader.
            var max = limits.MaxRecoveryRetries;
            var exhausted = await documents.Where(d =>
                    (d.Status == DocumentStatus.Processing && (d.RecoveryRetries ?? 0) >= max) ||
                    (d.Status == DocumentStatus.Pending && d.RecoveryRetries > max))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(d => d.Status, DocumentStatus.Failed)
                    .SetProperty(d => d.TotalChunks, 0)
                    .SetProperty(d => d.ProcessedAtUtc, DateTime.UtcNow)
                    .SetProperty(d => d.ErrorMessage, "Startup recovery retry limit reached. Reprocess the document to try again."), token);
            await interrupted.ExecuteUpdateAsync(update => update
                .SetProperty(d => d.RecoveryRetries, d => (d.RecoveryRetries ?? 0) + 1)
                .SetProperty(d => d.Status, DocumentStatus.Pending), token);
            await transaction.CommitAsync(token);
            if (exhausted > 0)
                logger.LogWarning("{Count} documents reached the startup recovery retry limit of {Limit}.", exhausted, max);

            return await documents.Where(d => d.Status == DocumentStatus.Pending)
                .OrderBy(d => d.CreatedAtUtc).ThenBy(d => d.Id)
                .Select(d => d.Id).ToArrayAsync(token);
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogError(error, "Startup ingestion recovery failed. Continuing with queued uploads.");
            return [];
        }
    }

    private async Task ProcessAsync(Guid id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var ingestor = scope.ServiceProvider.GetRequiredService<DocumentIngestor>();
            await ingestor.ProcessAsync(id, token);
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogError(error, "Ingestion failed for document {DocumentId}", id);
        }
    }
}
