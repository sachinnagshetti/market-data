using System.Text.Json;
using DreamAlpha.AiReview;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AiReviewHost.Tests;

[TestClass]
public sealed class ReviewEventStreamTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(10);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static JsonElement Packet(string frame)
    {
        Assert.IsTrue(frame.StartsWith("data: ", StringComparison.Ordinal));
        Assert.IsTrue(frame.EndsWith("\n\n", StringComparison.Ordinal));
        return JsonSerializer.Deserialize<JsonElement>(frame[6..^2]);
    }

    [TestMethod]
    public async Task QuietProviderGetsExplicitLocalHeartbeatUntilCompletion()
    {
        var firstHeartbeat = Signal(); var packets = new List<JsonElement>();
        await ReviewEventStream.RunAsync(async (emit, ct) =>
        {
            await firstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            await emit(new { type = "completed", report = new { text = "Done" } });
        }, (frame, ct) =>
        {
            var packet = Packet(frame); packets.Add(packet);
            if (packet.GetProperty("type").GetString() == "heartbeat") firstHeartbeat.TrySetResult();
            return Task.CompletedTask;
        }, default, Tick);

        var heartbeat = packets.First(x => x.GetProperty("type").GetString() == "heartbeat");
        Assert.IsTrue(heartbeat.GetProperty("elapsedSeconds").GetInt64() >= 0);
        StringAssert.Contains(heartbeat.GetProperty("message").GetString(), "local heartbeat");
        Assert.IsFalse(heartbeat.TryGetProperty("providerEventType", out _));
        Assert.AreEqual("completed", packets.Last().GetProperty("type").GetString());
        var count = packets.Count; await Task.Delay(Tick * 3); Assert.AreEqual(count, packets.Count);
    }

    [TestMethod]
    public async Task ConcurrentProviderAndHeartbeatWritesRemainCompleteSerializedFrames()
    {
        var firstHeartbeat = Signal(); var packets = new List<JsonElement>();
        var active = 0; var maximum = 0;
        await ReviewEventStream.RunAsync(async (emit, ct) =>
        {
            await Task.WhenAll(Enumerable.Range(0, 8).Select(i => emit(new { type = "delta", text = $"Part {i}" })));
            await firstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            await emit(new { type = "completed" });
        }, async (frame, ct) =>
        {
            var parallel = Interlocked.Increment(ref active);
            maximum = Math.Max(maximum, parallel);
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(3), ct);
                var packet = Packet(frame); packets.Add(packet);
                if (packet.GetProperty("type").GetString() == "heartbeat") firstHeartbeat.TrySetResult();
            }
            finally { Interlocked.Decrement(ref active); }
        }, default, Tick);
        Assert.AreEqual(1, maximum);
        Assert.AreEqual(8, packets.Count(x => x.GetProperty("type").GetString() == "delta"));
        Assert.AreEqual("completed", packets.Last().GetProperty("type").GetString());
    }

    [TestMethod]
    public async Task ProviderFailureStopsHeartbeatsAndNeverRepeatsProducer()
    {
        var firstHeartbeat = Signal(); var writes = 0; var calls = 0;
        var failure = await Assert.ThrowsExceptionAsync<AiFailure>(() => ReviewEventStream.RunAsync(async (emit, ct) =>
        {
            calls++; await firstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            throw new AiFailure("fixture_failure", "Fixture failure");
        }, (frame, ct) => { Interlocked.Increment(ref writes); firstHeartbeat.TrySetResult(); return Task.CompletedTask; }, default, Tick));
        Assert.AreEqual("fixture_failure", failure.Code); Assert.AreEqual(1, calls);
        var count = writes; await Task.Delay(Tick * 3); Assert.AreEqual(count, writes);
    }

    [TestMethod]
    public async Task DisconnectCancelsProducerAndEndsHeartbeatWriter()
    {
        var firstHeartbeat = Signal(); var producerCancelled = false; var writes = 0;
        using var disconnect = new CancellationTokenSource();
        var running = ReviewEventStream.RunAsync(async (emit, ct) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) { producerCancelled = true; throw; }
        }, (frame, ct) => { Interlocked.Increment(ref writes); firstHeartbeat.TrySetResult(); return Task.CompletedTask; }, disconnect.Token, Tick);
        await firstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(2)); disconnect.Cancel();
        try { await running; Assert.Fail("Disconnect must cancel the producer."); }
        catch (OperationCanceledException) { }
        Assert.IsTrue(producerCancelled);
        var count = writes; await Task.Delay(Tick * 3); Assert.AreEqual(count, writes);
    }

    [TestMethod]
    public async Task HeartbeatWriteFailureCancelsProviderAndIsObservedWithoutRetry()
    {
        var producerCancelled = false; var writes = 0; var calls = 0;
        await Assert.ThrowsExceptionAsync<IOException>(() => ReviewEventStream.RunAsync(async (emit, ct) =>
        {
            calls++;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) { producerCancelled = true; throw; }
        }, (frame, ct) => { writes++; throw new IOException("Disconnected fixture stream"); }, default, Tick));
        Assert.IsTrue(producerCancelled); Assert.AreEqual(1, calls); Assert.AreEqual(1, writes);
    }

    [TestMethod]
    public async Task TerminalErrorPreventsAnyLaterFrames()
    {
        var firstHeartbeat = Signal(); var types = new List<string>();
        await ReviewEventStream.RunAsync(async (emit, ct) =>
        {
            await firstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            await emit(new { type = "error", message = "Fixture error" });
            await Task.Delay(Tick * 3, ct);
            await emit(new { type = "delta", text = "Must not follow terminal event" });
        }, (frame, ct) =>
        {
            var type = Packet(frame).GetProperty("type").GetString()!; types.Add(type);
            if (type == "heartbeat") firstHeartbeat.TrySetResult(); return Task.CompletedTask;
        }, default, Tick);
        Assert.AreEqual("error", types.Last()); Assert.IsFalse(types.Contains("delta"));
    }
}
