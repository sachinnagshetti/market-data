using System.Text.Json;

namespace DreamAlpha.AiReview;

/// <summary>One serialized SSE writer, including local-only liveness while the provider is quiet.</summary>
public static class ReviewEventStream
{
    public static async Task RunAsync(
        Func<Func<object, Task>, CancellationToken, Task> produce,
        Func<string, CancellationToken, Task> write,
        CancellationToken disconnected,
        TimeSpan? heartbeatInterval = null,
        TimeProvider? clock = null)
    {
        var interval = heartbeatInterval ?? TimeSpan.FromSeconds(15);
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(heartbeatInterval));
        clock ??= TimeProvider.System;
        var started = clock.GetTimestamp();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
        using var gate = new SemaphoreSlim(1, 1);
        using var timer = new PeriodicTimer(interval, clock);
        var terminal = false;

        async Task Emit(object item)
        {
            var json = JsonSerializer.SerializeToElement(item, AiJson.Options);
            var isTerminal = json.TryGetProperty("type", out var type) && type.GetString() is "completed" or "error";
            await gate.WaitAsync(lifetime.Token);
            try
            {
                if (terminal) return;
                if (isTerminal) { terminal = true; timer.Dispose(); }
                // Write and flush are one critical section: heartbeat frames cannot split a provider frame.
                await write("data: " + json.GetRawText() + "\n\n", lifetime.Token);
            }
            catch { lifetime.Cancel(); throw; }
            finally { gate.Release(); }
        }

        async Task Heartbeats()
        {
            try
            {
                while (await timer.WaitForNextTickAsync(lifetime.Token))
                    await Emit(new
                    {
                        type = "heartbeat",
                        elapsedSeconds = (long)clock.GetElapsedTime(started).TotalSeconds,
                        message = "The local request connection is open. This is a local heartbeat, not an OpenAI progress update."
                    });
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch { lifetime.Cancel(); throw; }
        }

        lifetime.Token.ThrowIfCancellationRequested();
        var heartbeats = Heartbeats();
        try { await produce(Emit, lifetime.Token); }
        finally
        {
            lifetime.Cancel();
            // Also observes heartbeat write failures and waits until no more response writes can occur.
            await heartbeats;
        }
    }
}
