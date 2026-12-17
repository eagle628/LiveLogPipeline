using LiveLogPipeline.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LiveLogPipeline.Tests;

public sealed class ConcurrencyDisposeTests
{
    [Fact(Timeout = 5000)]
    public async Task ConcurrentLogging_FillsRingAndKeepsChronologicalSnapshot()
    {
        await using var provider = CreatePipeline(capacity: 100);
        var logger = provider.GetRequiredService<ILogger<ConcurrencyTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();
        var start = new Barrier(21);

        var loggingTasks = Enumerable.Range(0, 20).Select(taskIndex =>
            Task.Run(() =>
            {
                start.SignalAndWait();
                for (var index = 0; index < 50; index++)
                {
                    logger.LogInformation("task-{TaskIndex}-entry-{EntryIndex}", taskIndex, index);
                }
            })).ToArray();

        start.SignalAndWait();
        await Task.WhenAll(loggingTasks);

        await TestWait.WaitForCountAsync(pipeline, pipeline.Capacity);
        var snapshot = pipeline.GetSnapshot();

        Assert.Equal(pipeline.Capacity, snapshot.Length);
        Assert.All(snapshot, entry => Assert.NotEqual(default, entry.Timestamp));

        for (var index = 1; index < snapshot.Length; index++)
        {
            Assert.True(snapshot[index - 1].SequenceId <= snapshot[index].SequenceId);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task ConcurrentSnapshotAndCopyTo_NeverObservePartialState()
    {
        await using var provider = CreatePipeline(capacity: 80);
        var logger = provider.GetRequiredService<ILogger<ConcurrencyTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();
        var start = new Barrier(2);

        var loggingTask = Task.Run(() =>
        {
            start.SignalAndWait();
            for (var index = 0; index < 500; index++)
            {
                logger.LogInformation("message-{Index}", index);
            }
        });

        start.SignalAndWait();
        var destination = new LogEntry[pipeline.Capacity];
        while (!loggingTask.IsCompleted)
        {
            var snapshot = pipeline.GetSnapshot();
            Assert.True(snapshot.Length <= pipeline.Capacity);
            Assert.True(IsSequenceChronological(snapshot));

            var copiedCount = pipeline.CopyTo(destination);
            Assert.True(copiedCount <= destination.Length);
            Assert.True(IsSequenceChronological(destination.AsSpan(0, copiedCount)));

            await Task.Yield();
        }

        await loggingTask;
    }

    [Fact(Timeout = 5000)]
    public async Task ChannelDropOldest_KeepsNewestCapacityEntries()
    {
        await using var core = CreateCore(capacity: 5, maxBatchSize: 100);

        for (var index = 1; index <= 1000; index++)
        {
            core.Enqueue(CreateEntry(index));
        }

        await TestWait.WaitForCountAsync(core, core.Capacity);
        var snapshot = core.GetSnapshot();

        Assert.Equal(5, snapshot.Length);
        Assert.Equal(5, snapshot.Select(entry => entry.SequenceId).Distinct().Count());
        Assert.True(IsSequenceChronological(snapshot));
    }

    [Fact(Timeout = 5000)]
    public async Task DisposeAndLoggingInParallel_NeverThrowsAndIdempotentlyStops()
    {
        var core = CreateCore(capacity: 20, maxBatchSize: 10);
        var start = new Barrier(2);
        var loggingTask = Task.Run(() =>
        {
            start.SignalAndWait();
            for (var index = 0; index < 500; index++)
            {
                core.Enqueue(CreateEntry(index));
            }
        });

        start.SignalAndWait();
        var disposeTasks = Enumerable.Range(0, 10)
            .Select(_ => core.DisposeAsync().AsTask())
            .ToArray();

        await Task.WhenAll(disposeTasks);
        await loggingTask;
        await core.DisposeAsync();

        Assert.True(core.IsDisposed);
        var beforeCount = core.Count;
        core.Enqueue(CreateEntry(999));
        Assert.Equal(beforeCount, core.Count);
    }

    [Fact(Timeout = 5000)]
    public async Task DisposeConcurrentWithILogger_LoggerCallsDoNotThrow()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline(options =>
        {
            options.MaxCapacity = 20;
            options.MaxBatchSize = 10;
        }));

        await using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<ConcurrencyTestCategory>>();
        var start = new Barrier(2);
        var loggingTask = Task.Run(() =>
        {
            start.SignalAndWait();
            for (var index = 0; index < 500; index++)
            {
                logger.LogInformation("message-{Index}", index);
            }
        });

        start.SignalAndWait();
        await provider.DisposeAsync();
        await loggingTask;
    }

    private static ServiceProvider CreatePipeline(int capacity)
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline(options =>
        {
            options.MaxCapacity = capacity;
            options.MaxBatchSize = 100;
            options.FlushInterval = TimeSpan.FromSeconds(10);
        }));

        return services.BuildServiceProvider();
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

    private static bool IsSequenceChronological(ReadOnlySpan<LogEntry> entries)
    {
        for (var index = 1; index < entries.Length; index++)
        {
            if (entries[index - 1].SequenceId > entries[index].SequenceId)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSequenceChronological(LogEntry[] entries)
    {
        for (var index = 1; index < entries.Length; index++)
        {
            if (entries[index - 1].SequenceId > entries[index].SequenceId)
            {
                return false;
            }
        }

        return true;
    }

    private static LogEntry CreateEntry(int index)
    {
        return new LogEntry(
            SequenceId: 0,
            Timestamp: DateTimeOffset.UtcNow,
            LogLevel: LogLevel.Information,
            EventId: new EventId(index),
            Category: "ConcurrencyTest",
            Message: $"entry-{index}",
            Exception: null,
            ManagedThreadId: Environment.CurrentManagedThreadId);
    }

    private sealed class ConcurrencyTestCategory;
}
