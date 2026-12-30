using System.Runtime.CompilerServices;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Domain.Enums;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DocuMind.Infrastructure.AI;

public sealed class CachedRagService(RagOrchestrator rag, IConnectionMultiplexer redis,
    ApplicationDbContext db, AiOptions options, ILogger<CachedRagService> logger) : IRagService
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private IQueryable<Guid> CompletedIds(Guid? documentId)
    {
        var scope = db.Documents.Where(d => d.Status == DocumentStatus.Completed);
        if (documentId.HasValue) scope = scope.Where(d => d.Id == documentId.Value);
        return scope.OrderBy(d => d.Id).Select(d => d.Id);
    }

    private async Task<ChatResponseDto> GenerateAsync(string question, Guid? documentId,
        Guid[] ids, CancellationToken token)
    {
        var answer = new StringBuilder();
        await foreach (var chunk in rag.StreamAsync(question, documentId, ids, token))
        {
            if (chunk.Citations is not null)
                return new ChatResponseDto(answer.ToString(), chunk.Citations);
            answer.Append(chunk.Text);
        }
        throw new InvalidDataException("The response ended before its citations.");
    }

    public async Task<ChatResponseDto> AskAsync(string question, Guid? documentId, CancellationToken cancellationToken)
    {
        // Completed documents are immutable. Include their IDs so additions and deletions
        // change the key even if Redis was offline during the change.
        var ids = await CompletedIds(documentId).ToArrayAsync(cancellationToken);
        if (ids.Length == 0 || !redis.IsConnected)
            return await GenerateAsync(question, documentId, ids, cancellationToken);

        var normalized = string.Join(' ', question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        // A provisional overview must not mask a newly published summary for the cache TTL.
        var summaryReady = ids.Length == 1 && await db.DocumentSummaries
            .AnyAsync(s => s.DocumentId == ids[0] && s.Content != null, cancellationToken);
        var input = JsonSerializer.SerializeToUtf8Bytes(new
        {
            db.TenantId, documentId, ids, normalized, summaryReady, options.Mode, options.ChatModel, options.CloudChatModel,
            options.EmbeddingModel, options.MaxDistance, options.TopK
        });
        var key = "documind:chat:v4:" + Convert.ToHexString(SHA256.HashData(input));
        var cache = redis.GetDatabase();
        try
        {
            var value = await cache.StringGetAsync(key).WaitAsync(cancellationToken);
            if (value.HasValue && JsonSerializer.Deserialize<ChatResponseDto>(value.ToString()) is { } answer)
                return answer;
        }
        catch (Exception ex) when (ex is RedisException or JsonException or TimeoutException)
        {
            logger.LogWarning("Chat cache read failed ({Type})", ex.GetType().Name);
        }

        var result = await GenerateAsync(question, documentId, ids, cancellationToken);
        if (result.Citations.Count > 0)
        {
            try
            {
                await cache.StringSetAsync(key, JsonSerializer.Serialize(result), Lifetime).WaitAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                logger.LogWarning("Chat cache write failed ({Type})", ex.GetType().Name);
            }
        }
        return result;
    }

    public async IAsyncEnumerable<StreamChunkDto> StreamAsync(string question, Guid? documentId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Streaming only needs to distinguish empty, single-document and multi-document scopes.
        var scope = await CompletedIds(documentId).Take(2).ToArrayAsync(cancellationToken);
        await foreach (var chunk in rag.StreamAsync(question, documentId, scope, cancellationToken))
            yield return chunk;
    }
}
