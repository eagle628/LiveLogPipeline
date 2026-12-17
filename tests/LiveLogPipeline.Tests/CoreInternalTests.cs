using LiveLogPipeline.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LiveLogPipeline.Tests;

public sealed class CoreInternalTests
{
    [Fact(Timeout = 5000)]
    public async Task Core_CanBeCreatedWithInternalCapacityAndPublicProperties()
    {
        await using var core = CreateCore(capacity: 4, maxBatchSize: 2);

        Assert.Equal(4, core.Capacity);
        Assert.Equal(0, core.Count);
        Assert.False(core.IsDisposed);
    }

    [Fact(Timeout = 5000)]
    public async Task Core_DirectEnqueueMaintainsChronologicalRing()
    {
        await using var core = CreateCore(capacity: 5, maxBatchSize: 1);

        for (var index = 1; index <= 3; index++)
        {
            var batchTask = TestWait.WaitForBatchAsync(core);
            core.Enqueue(CreateEntry(index));
            _ = await batchTask;
        }

        var snapshot = core.GetSnapshot();

        Assert.Equal(["entry-1", "entry-2", "entry-3"], snapshot.Select(entry => entry.Message));
        Assert.Equal([0, 1, 2], snapshot.Select(entry => entry.SequenceId));
    }

    [Fact(Timeout = 5000)]
    public async Task Core_DirectEnqueueWrapsAtCapacity()
    {
        await using var core = CreateCore(capacity: 3, maxBatchSize: 1);

        for (var index = 1; index <= 5; index++)
        {
            var batchTask = TestWait.WaitForBatchAsync(core);
            core.Enqueue(CreateEntry(index));
            _ = await batchTask;
        }

        var snapshot = core.GetSnapshot();

        Assert.Equal(3, core.Count);
        Assert.Equal(["entry-3", "entry-4", "entry-5"], snapshot.Select(entry => entry.Message));
        Assert.Equal([2, 3, 4], snapshot.Select(entry => entry.SequenceId));
    }

    [Fact(Timeout = 5000)]
    public async Task Core_CopyToUsesCapacityAwareRingCopy()
    {
        await using var core = CreateCore(capacity: 3, maxBatchSize: 1);

        for (var index = 1; index <= 4; index++)
        {
            var batchTask = TestWait.WaitForBatchAsync(core);
            core.Enqueue(CreateEntry(index));
            _ = await batchTask;
        }

        var destination = new LogEntry[3];
        var copiedCount = core.CopyTo(destination);

        Assert.Equal(3, copiedCount);
        Assert.Equal(["entry-2", "entry-3", "entry-4"], destination.Select(entry => entry.Message));
    }

    [Fact(Timeout = 5000)]
    public async Task Core_CopyToRejectsTooSmallDestination()
    {
        await using var core = CreateCore(capacity: 3, maxBatchSize: 1);
        var batchTask = TestWait.WaitForBatchAsync(core);

        core.Enqueue(CreateEntry(1));
        _ = await batchTask;

        var exception = Assert.Throws<ArgumentException>(() => core.CopyTo(Array.Empty<LogEntry>().AsSpan()));
        Assert.Equal("destination", exception.ParamName);
    }

    [Fact(Timeout = 5000)]
    public async Task Core_DisposeIsIdempotentAndStopsFurtherEnqueue()
    {
        var core = CreateCore(capacity: 3, maxBatchSize: 1);
        core.LogBatchReceived += static _ => { };
        core.LogBatchReceivedFast += static _ => { };

        await core.DisposeAsync();
        await core.DisposeAsync();

        var beforeCount = core.Count;
        core.Enqueue(CreateEntry(99));

        Assert.True(core.IsDisposed);
        Assert.Equal(beforeCount, core.Count);
    }

    private static LiveLogPipelineCore CreateCore(int capacity, int maxBatchSize)
    {
        var options = Options.Create(new LiveLogPipelineOptions
        {
            MaxCapacity = capacity,
            MaxBatchSize = maxBatchSize,
            FlushInterval = TimeSpan.FromSeconds(10),
            Mode = BatchMode.Periodic
        });
        var loggerFactory = new LiveLogPipelineCoreLoggerFactory(() => NullLoggerFactory.Instance);

        return new LiveLogPipelineCore(loggerFactory, options, TimeProvider.System);
    }

    private static LogEntry CreateEntry(int index)
    {
        return new LogEntry(
            SequenceId: 0,
            Timestamp: DateTimeOffset.UtcNow,
            LogLevel: LogLevel.Information,
            EventId: new EventId(index),
            Category: "CoreTest",
            Message: $"entry-{index}",
            Exception: null,
            ManagedThreadId: Environment.CurrentManagedThreadId);
    }
}
