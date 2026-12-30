using DocuMind.Application.Abstractions;
using DocuMind.Domain.Entities;
using DocuMind.Domain.Enums;
using DocuMind.Infrastructure.AI;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class DocumentIngestor(
    ApplicationDbContext db,
    IEnumerable<ITextExtractor> extractors,
    ITextChunker chunker,
    IEmbeddingGenerator embeddings,
    DocumentStorage storage,
    InferenceActivity activity)
{
    private const int BatchSize = 10;

    public async Task ProcessAsync(Guid documentId, CancellationToken cancellationToken)
    {
        // The worker runs outside HTTP. Only process the server-generated ID from the internal queue.
        var queued = db.Documents.IgnoreQueryFilters().Where(d => d.Id == documentId);
        var document = await queued.SingleOrDefaultAsync(cancellationToken);
        if (document?.Status != DocumentStatus.Pending) return;

        using var foreground = activity.BeginForeground();
        document.MarkAsProcessing();
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another worker claimed the same document, or it was deleted.
            return;
        }

        try
        {
            var extractor = extractors.SingleOrDefault(e => e.ContentType == document.ContentType)
                ?? throw new InvalidDataException("Unsupported content type.");
            using var input = new FileStream(storage.PathFor(document.Id), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            var chunks = extractor.Extract(input, cancellationToken).SelectMany(chunker.Split);
            var index = 0;

            foreach (var batch in chunks.Chunk(BatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var vectors = await embeddings.GenerateAsync(batch.Select(c => c.Content).ToArray(), cancellationToken);
                if (vectors.Count != batch.Length)
                    throw new InvalidDataException("Unexpected number of embeddings.");

                for (var i = 0; i < batch.Length; i++)
                {
                    var chunk = batch[i];
                    db.DocumentChunks.Add(new DocumentChunk(document.Id, index++, chunk.PageNumber,
                        chunk.Content, chunk.TokenCount, vectors[i]));
                }
            }

            if (index == 0)
                document.MarkAsFailed("No readable text found. Check the scan quality and OCR language, or upload a text-based file.");
            else
            {
                document.MarkAsCompleted(index);
                db.DocumentSummaries.Add(new DocumentSummary { DocumentId = document.Id });
            }
            // A single EF Core transaction publishes the chunks and completed status together.
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Leave the claim in Processing for startup recovery on a normal shutdown.
            throw;
        }
        catch (Exception ex)
        {
            // Discard staged chunks and any uncommitted state before recording the failure.
            db.ChangeTracker.Clear();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var failed = await queued.SingleOrDefaultAsync(timeout.Token);
            if (failed?.Status == DocumentStatus.Processing)
            {
                failed.MarkAsFailed(ex switch
                {
                    TimeoutException => "OCR timed out. Try reprocessing the document.",
                    OcrException => "OCR could not read a page. Check the PDF and OCR configuration.",
                    System.ClientModel.ClientResultException or HttpRequestException or OperationCanceledException
                        => "Embedding request failed. Check the model service before reprocessing.",
                    AggregateException a when a.Flatten().InnerExceptions.Any(e => e is OperationCanceledException or HttpRequestException)
                        => "Embedding retries exhausted. Try reprocessing the document later.",
                    FileNotFoundException => "Source file missing.",
                    InvalidDataException => "Invalid document or embedding response.",
                    _ => "Document processing failed."
                });
                await db.SaveChangesAsync(timeout.Token);
            }
            throw;
        }
    }
}
