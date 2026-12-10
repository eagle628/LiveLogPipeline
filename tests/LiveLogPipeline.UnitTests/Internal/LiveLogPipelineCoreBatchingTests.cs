using LiveLogPipeline.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace LiveLogPipeline.UnitTests.Internal;

public sealed class LiveLogPipelineCoreBatchingTests
{
    private static readonly TimeSpan _flushInterval = TimeSpan.FromSeconds(10);

    [Fact]
    public void Periodic_WhenMoreEntriesArrive_FlushesAtFirstEntryDeadline()
    {
        var clock = new FakeTimeProvider();
        using var pipeline = CreatePipeline(clock, BatchMode.Periodic);
        var batches = new List<LogEntry[]>();
        pipeline.LogBatchReceived += args => batches.Add(args.Entries.ToArray());
        LogEntry first = CreateEntry(1);
        LogEntry second = CreateEntry(2);

        pipeline.Push(first);
        clock.Advance(TimeSpan.FromSeconds(6));
        pipeline.Push(second);
        clock.Advance(TimeSpan.FromSeconds(4) - TimeSpan.FromTicks(1));
        Assert.Empty(batches);

        clock.Advance(TimeSpan.FromTicks(1));

        Assert.Equal([first, second], Assert.Single(batches));
        clock.Advance(_flushInterval);
        _ = Assert.Single(batches);
    }

    [Fact]
    public void Debounce_WhenMoreEntriesArrive_FlushesAtLastEntryDeadline()
    {
        var clock = new FakeTimeProvider();
        using var pipeline = CreatePipeline(clock, BatchMode.Debounce);
        var batches = new List<LogEntry[]>();
        pipeline.LogBatchReceived += args => batches.Add(args.Entries.ToArray());
        LogEntry first = CreateEntry(1);
        LogEntry second = CreateEntry(2);

        pipeline.Push(first);
        clock.Advance(TimeSpan.FromSeconds(6));
        pipeline.Push(second);
        clock.Advance(_flushInterval - TimeSpan.FromTicks(1));
        Assert.Empty(batches);

        clock.Advance(TimeSpan.FromTicks(1));

        Assert.Equal([first, second], Assert.Single(batches));
        clock.Advance(_flushInterval);
        _ = Assert.Single(batches);
    }

    [Theory]
    [InlineData(BatchMode.Periodic)]
    [InlineData(BatchMode.Debounce)]
    public void Push_WhenBatchReachesMaximum_FlushesImmediatelyAndRestartsTimer(BatchMode mode)
    {
        var clock = new FakeTimeProvider();
        using var pipeline = CreatePipeline(clock, mode, maxBatchSize: 2);
        var batches = new List<LogEntry[]>();
        pipeline.LogBatchReceived += args => batches.Add(args.Entries.ToArray());
        LogEntry first = CreateEntry(1);
        LogEntry second = CreateEntry(2);
        LogEntry third = CreateEntry(3);

        pipeline.Push(first);
        clock.Advance(TimeSpan.FromSeconds(6));
        pipeline.Push(second);
        Assert.Equal([first, second], Assert.Single(batches));

        clock.Advance(TimeSpan.FromSeconds(2));
        pipeline.Push(third);
        clock.Advance(TimeSpan.FromSeconds(2));
        _ =Assert.Single(batches);

        clock.Advance(TimeSpan.FromSeconds(8));
        Assert.Equal(2, batches.Count);
        Assert.Equal([third], batches[1]);
        clock.Advance(_flushInterval);
        Assert.Equal(2, batches.Count);
    }

    [Theory]
    [InlineData(BatchMode.Periodic)]
    [InlineData(BatchMode.Debounce)]
    public void Flush_SafeAndFastPathsReceiveSameOrderedEntries_AndSafeBatchesRemainValid(
        BatchMode mode)
    {
        var clock = new FakeTimeProvider();
        using var pipeline = CreatePipeline(clock, mode, maxBatchSize: 2);
        var safeBatches = new List<ReadOnlyMemory<LogEntry>>();
        var fastBatches = new List<LogEntry[]>();
        pipeline.LogBatchReceived += args => safeBatches.Add(args.Entries);
        pipeline.LogBatchReceivedFast += entries => fastBatches.Add(entries.ToArray());
        LogEntry first = CreateEntry(1);
        LogEntry second = CreateEntry(2);
        LogEntry third = CreateEntry(3);

        pipeline.Push(first);
        pipeline.Push(second);
        pipeline.Push(third);
        clock.Advance(_flushInterval);

        Assert.Equal(2, safeBatches.Count);
        Assert.Equal(2, fastBatches.Count);
        Assert.Equal([first, second], safeBatches[0].ToArray());
        Assert.Equal([third], safeBatches[1].ToArray());
        Assert.Equal(safeBatches[0].ToArray(), fastBatches[0]);
        Assert.Equal(safeBatches[1].ToArray(), fastBatches[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Flush_WhenSubscriberThrows_NotifiesOtherSubscribersAndLaterBatches(bool fast)
    {
        var clock = new FakeTimeProvider();
        using var pipeline = CreatePipeline(clock, BatchMode.Periodic, maxBatchSize: 1);
        var received = new List<LogEntry[]>();
        int throwingCalls = 0;
        Subscribe(pipeline, fast, _ =>
        {
            throwingCalls++;
            throw new InvalidOperationException("Subscriber failure");
        });
        Subscribe(pipeline, fast, received.Add);
        LogEntry first = CreateEntry(1);
        LogEntry second = CreateEntry(2);

        pipeline.Push(first);
        pipeline.Push(second);

        Assert.Equal(2, throwingCalls);
        Assert.Equal(2, received.Count);
        Assert.Equal([first], received[0]);
        Assert.Equal([second], received[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Flush_WhenOnlySubscriberThrows_PushDoesNotThrow(bool fast)
    {
        var clock = new FakeTimeProvider();
        using var pipeline = CreatePipeline(clock, BatchMode.Periodic, maxBatchSize: 1);
        int calls = 0;
        Subscribe(pipeline, fast, _ =>
        {
            calls++;
            throw new InvalidOperationException("Subscriber failure");
        });

        Exception? exception = Record.Exception(() => pipeline.Push(CreateEntry(1)));

        Assert.Null(exception);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Flush_WhenOnePathThrows_StillNotifiesOtherPath(bool throwingFast)
    {
        var clock = new FakeTimeProvider();
        using var pipeline = CreatePipeline(clock, BatchMode.Periodic, maxBatchSize: 1);
        var received = new List<LogEntry[]>();
        Subscribe(pipeline, throwingFast, _ => throw new InvalidOperationException("Subscriber failure"));
        Subscribe(pipeline, !throwingFast, received.Add);
        LogEntry entry = CreateEntry(1);

        pipeline.Push(entry);
        clock.Advance(_flushInterval);

        Assert.Equal([entry], Assert.Single(received));
    }

    [Fact]
    public void Flush_AfterUnsubscribing_DoesNotNotifyRemovedHandlers()
    {
        var clock = new FakeTimeProvider();
        using var pipeline = CreatePipeline(clock, BatchMode.Periodic, maxBatchSize: 1);
        int safeCalls = 0;
        int fastCalls = 0;
        Action<LogBatchEventArgs> safe = _ => safeCalls++;
        LogBatchSpanAction fast = _ => fastCalls++;
        pipeline.LogBatchReceived += safe;
        pipeline.LogBatchReceivedFast += fast;
        pipeline.Push(CreateEntry(1));
        pipeline.LogBatchReceived -= safe;
        pipeline.LogBatchReceivedFast -= fast;

        pipeline.Push(CreateEntry(2));

        Assert.Equal(1, safeCalls);
        Assert.Equal(1, fastCalls);
    }

    [Theory]
    [InlineData(BatchMode.Periodic)]
    [InlineData(BatchMode.Debounce)]
    public void Flush_WithoutSubscribers_DoesNotDeliverOldEntriesToLaterSubscriber(BatchMode mode)
    {
        var clock = new FakeTimeProvider();
        using var pipeline = CreatePipeline(clock, mode);
        pipeline.Push(CreateEntry(1));
        clock.Advance(_flushInterval);
        var batches = new List<LogEntry[]>();
        pipeline.LogBatchReceived += args => batches.Add(args.Entries.ToArray());
        LogEntry second = CreateEntry(2);

        pipeline.Push(second);
        clock.Advance(_flushInterval);

        Assert.Equal([second], Assert.Single(batches));
    }

    [Theory]
    [InlineData(BatchMode.Periodic)]
    [InlineData(BatchMode.Debounce)]
    public void Dispose_WithPendingEntries_DoesNotNotifySubscribers(BatchMode mode)
    {
        var clock = new FakeTimeProvider();
        using var pipeline = CreatePipeline(clock, mode);
        int safeCalls = 0;
        int fastCalls = 0;
        pipeline.LogBatchReceived += _ => safeCalls++;
        pipeline.LogBatchReceivedFast += _ => fastCalls++;
        pipeline.Push(CreateEntry(1));

        pipeline.Dispose();
        clock.Advance(_flushInterval);
        pipeline.Push(CreateEntry(2));
        clock.Advance(_flushInterval);

        Assert.Equal(0, safeCalls);
        Assert.Equal(0, fastCalls);
    }

    private static LiveLogPipelineCore CreatePipeline(
        TimeProvider clock,
        BatchMode mode,
        int maxBatchSize = 10)
    {
        return new LiveLogPipelineCore(
            Options.Create(new LiveLogPipelineOptions
            {
                MinimumRetainedEntryCount = 4,
                FlushInterval = _flushInterval,
                MaxBatchSize = maxBatchSize,
                Mode = mode,
            }),
            clock);
    }

    private static void Subscribe(
        LiveLogPipelineCore pipeline,
        bool fast,
        Action<LogEntry[]> handler)
    {
        if (fast)
        {
            pipeline.LogBatchReceivedFast += entries => handler(entries.ToArray());
        }
        else
        {
            pipeline.LogBatchReceived += args => handler(args.Entries.ToArray());
        }
    }

    private static LogEntry CreateEntry(long sequenceId)
    {
        return new LogEntry(
            sequenceId,
            DateTimeOffset.UnixEpoch.AddTicks(sequenceId),
            LogLevel.Information,
            new EventId((int)sequenceId),
            "TestCategory",
            $"Message {sequenceId}");
    }
}
