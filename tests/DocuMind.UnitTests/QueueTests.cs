using DocuMind.Application.Documents;

namespace DocuMind.UnitTests;

public class QueueTests
{
    [Fact]
    public async Task A_full_queue_waits_for_capacity_without_dropping_the_oldest_item()
    {
        var queue = new IngestionQueue();
        var first = Guid.NewGuid();
        await queue.EnqueueAsync(first);
        for (var i = 1; i < 100; i++) await queue.EnqueueAsync(Guid.NewGuid());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pending = queue.EnqueueAsync(Guid.NewGuid(), timeout.Token);
        Assert.False(pending.IsCompleted);
        await using var reader = queue.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(first, reader.Current);
        await pending;
    }
}
