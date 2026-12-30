namespace DocuMind.Infrastructure.AI;

// Ollama has one CPU chat slot. Give foreground work priority between summary
// prompts, without locking out new uploads or waiting for the whole summary.
public sealed class InferenceActivity
{
    private int _active;
    private long _lastCompletion = Environment.TickCount64;

    public IDisposable BeginForeground()
    {
        Interlocked.Increment(ref _active);
        return new Lease(this);
    }

    private sealed class Lease(InferenceActivity owner) : IDisposable
    {
        public void Dispose()
        {
            Volatile.Write(ref owner._lastCompletion, Environment.TickCount64);
            Interlocked.Decrement(ref owner._active);
        }
    }

    public async Task WaitForIdleAsync(CancellationToken token)
    {
        // Allow a short gap between consecutive requests, including upload batches.
        while (Volatile.Read(ref _active) != 0 ||
               Environment.TickCount64 - Volatile.Read(ref _lastCompletion) < 2000)
            await Task.Delay(500, token);
    }
}
