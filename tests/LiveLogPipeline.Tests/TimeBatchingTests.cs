using LiveLogPipeline.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace LiveLogPipeline.Tests;

public sealed class TimeBatchingTests
{
    [Fact(Timeout = 5000)]
    public async Task Periodic_FlushesAtIntervalAfterFirstLog()
    {
        var fakeTime = new FakeTimeProvider();
        await using var core = CreateCore(fakeTime, BatchMode.Periodic, maxBatchSize: 10);
        var batchTask = TestWait.WaitForBatchAsync(core);

        core.Enqueue(CreateEntry(1));
        await TestWait.WaitForCountAsync(core, 1);

        fakeTime.Advance(TimeSpan.FromMilliseconds(100));
        var batch = await batchTask;

        _ = Assert.Single(batch.Entries.ToArray());
        Assert.Equal("entry-1", batch.Entries.Span[0].Message);
    }

    [Fact(Timeout = 5000)]
    public async Task Periodic_AdditionalLogDoesNotResetTimer()
    {
        var fakeTime = new FakeTimeProvider();
        await using var core = CreateCore(fakeTime, BatchMode.Periodic, maxBatchSize: 10);
        var batchTask = TestWait.WaitForBatchAsync(core);

        core.Enqueue(CreateEntry(1));
        await TestWait.WaitForCountAsync(core, 1);
        fakeTime.Advance(TimeSpan.FromMilliseconds(50));

        core.Enqueue(CreateEntry(2));
        await TestWait.WaitForCountAsync(core, 2);
        fakeTime.Advance(TimeSpan.FromMilliseconds(50));

        var batch = await batchTask;
        Assert.Equal(2, batch.Entries.Length);
        Assert.Equal(["entry-1", "entry-2"], batch.Entries.ToArray().Select(entry => entry.Message));
    }

    [Fact(Timeout = 5000)]
    public async Task Periodic_MaxBatchSizeFlushesWithoutWaitingForTimer()
    {
        var fakeTime = new FakeTimeProvider();
        var initialTime = fakeTime.GetUtcNow();
        await using var core = CreateCore(fakeTime, BatchMode.Periodic, maxBatchSize: 2);
        var batchTask = TestWait.WaitForBatchAsync(core);

        core.Enqueue(CreateEntry(1));
        await TestWait.WaitForCountAsync(core, 1);
        core.Enqueue(CreateEntry(2));

        var batch = await batchTask;

        Assert.Equal(2, batch.Entries.Length);
        Assert.Equal(["entry-1", "entry-2"], batch.Entries.ToArray().Select(entry => entry.Message));
        Assert.Equal(initialTime, fakeTime.GetUtcNow());
    }

    [Fact(Timeout = 5000)]
    public async Task Debounce_FlushesAfterQuietIntervalFromLatestLog()
    {
        var fakeTime = new FakeTimeProvider();
        await using var core = CreateCore(fakeTime, BatchMode.Debounce, maxBatchSize: 10);
        var batchTask = TestWait.WaitForBatchAsync(core);

        core.Enqueue(CreateEntry(1));
        await TestWait.WaitForCountAsync(core, 1);
        fakeTime.Advance(TimeSpan.FromMilliseconds(50));

        core.Enqueue(CreateEntry(2));
        await TestWait.WaitForCountAsync(core, 2);
        fakeTime.Advance(TimeSpan.FromMilliseconds(99));

        var wasCompleted = batchTask.IsCompleted;
        Assert.False(wasCompleted);

        fakeTime.Advance(TimeSpan.FromMilliseconds(1));
        var batch = await batchTask;

        Assert.Equal(2, batch.Entries.Length);
        Assert.Equal(["entry-1", "entry-2"], batch.Entries.ToArray().Select(entry => entry.Message));
    }

    [Fact(Timeout = 5000)]
    public async Task Debounce_MaxBatchSizeFlushesBeforeQuietInterval()
    {
        var fakeTime = new FakeTimeProvider();
        var initialTime = fakeTime.GetUtcNow();
        await using var core = CreateCore(fakeTime, BatchMode.Debounce, maxBatchSize: 2);
        var batchTask = TestWait.WaitForBatchAsync(core);

        core.Enqueue(CreateEntry(1));
        await TestWait.WaitForCountAsync(core, 1);
        fakeTime.Advance(TimeSpan.FromMilliseconds(25));
        core.Enqueue(CreateEntry(2));

        var batch = await batchTask;

        Assert.Equal(2, batch.Entries.Length);
        Assert.Equal(initialTime.Add(TimeSpan.FromMilliseconds(25)), fakeTime.GetUtcNow());
    }

    private static LiveLogPipelineCore CreateCore(
        FakeTimeProvider fakeTime,
        BatchMode mode,
        int maxBatchSize)
    {
        var options = Options.Create(new LiveLogPipelineOptions
        {
            MaxCapacity = 20,
            MaxBatchSize = maxBatchSize,
            FlushInterval = TimeSpan.FromMilliseconds(100),
            Mode = mode
        });
        var loggerFactory = new LiveLogPipelineCoreLoggerFactory(() => NullLoggerFactory.Instance);

        return new LiveLogPipelineCore(loggerFactory, options, fakeTime);
    }

    private static LogEntry CreateEntry(int index)
    {
        return new LogEntry(
            SequenceId: 0,
            Timestamp: DateTimeOffset.UtcNow,
            LogLevel: LogLevel.Information,
            EventId: new EventId(index),
            Category: "TimeTest",
            Message: $"entry-{index}",
            Exception: null,
            ManagedThreadId: Environment.CurrentManagedThreadId);
    }
}
