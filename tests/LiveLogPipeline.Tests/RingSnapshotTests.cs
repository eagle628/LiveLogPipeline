using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LiveLogPipeline.Tests;

public sealed class RingSnapshotTests
{
    [Fact(Timeout = 5000)]
    public async Task GetSnapshot_ReturnsChronologicalEntries()
    {
        await using var provider = CreatePipeline(capacity: 5);
        var logger = provider.GetRequiredService<ILogger<RingTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();

        for (var index = 1; index <= 3; index++)
        {
            var batchTask = TestWait.WaitForBatchAsync(pipeline);
            logger.LogInformation("message-{Index}", index);
            _ = await batchTask;
        }

        var snapshot = pipeline.GetSnapshot();

        Assert.Equal(3, snapshot.Length);
        Assert.Equal(["message-1", "message-2", "message-3"], snapshot.Select(entry => entry.Message));
        Assert.Equal([0, 1, 2], snapshot.Select(entry => entry.SequenceId));
    }

    [Fact(Timeout = 5000)]
    public async Task GetSnapshot_DropsOldestWhenCapacityIsExceeded()
    {
        await using var provider = CreatePipeline(capacity: 3);
        var logger = provider.GetRequiredService<ILogger<RingTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();

        for (var index = 1; index <= 4; index++)
        {
            var batchTask = TestWait.WaitForBatchAsync(pipeline);
            logger.LogInformation("message-{Index}", index);
            _ = await batchTask;
        }

        var snapshot = pipeline.GetSnapshot();

        Assert.Equal(3, pipeline.Count);
        Assert.Equal(3, pipeline.Capacity);
        Assert.Equal(["message-2", "message-3", "message-4"], snapshot.Select(entry => entry.Message));
        Assert.Equal([1, 2, 3], snapshot.Select(entry => entry.SequenceId));
    }

    [Fact(Timeout = 5000)]
    public async Task GetSnapshot_ReturnsIndependentArray()
    {
        await using var provider = CreatePipeline(capacity: 3);
        var logger = provider.GetRequiredService<ILogger<RingTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();
        var batchTask = TestWait.WaitForBatchAsync(pipeline);

        logger.LogInformation("original");
        _ =await batchTask;

        var snapshot = pipeline.GetSnapshot();
        snapshot[0] = default;

        Assert.Equal("original", pipeline.GetSnapshot()[0].Message);
    }

    [Fact(Timeout = 5000)]
    public async Task CopyTo_CopiesEntriesInChronologicalOrder()
    {
        await using var provider = CreatePipeline(capacity: 5);
        var logger = provider.GetRequiredService<ILogger<RingTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();

        for (var index = 1; index <= 3; index++)
        {
            var batchTask = TestWait.WaitForBatchAsync(pipeline);
            logger.LogInformation("message-{Index}", index);
            _ = await batchTask;
        }

        var destination = new LogEntry[4];
        var copiedCount = pipeline.CopyTo(destination);

        Assert.Equal(3, copiedCount);
        Assert.Equal(["message-1", "message-2", "message-3"], destination.Take(copiedCount).Select(entry => entry.Message));
    }

    [Fact(Timeout = 5000)]
    public async Task CopyTo_WrapsRingAndReturnsNewestCapacityEntries()
    {
        await using var provider = CreatePipeline(capacity: 3);
        var logger = provider.GetRequiredService<ILogger<RingTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();

        for (var index = 1; index <= 5; index++)
        {
            var batchTask = TestWait.WaitForBatchAsync(pipeline);
            logger.LogInformation("message-{Index}", index);
            _ = await batchTask;
        }

        var destination = new LogEntry[3];
        var copiedCount = pipeline.CopyTo(destination);

        Assert.Equal(3, copiedCount);
        Assert.Equal(["message-3", "message-4", "message-5"], destination.Select(entry => entry.Message));
    }

    [Fact(Timeout = 5000)]
    public async Task CopyTo_ThrowsWhenDestinationIsTooSmall()
    {
        await using var provider = CreatePipeline(capacity: 3);
        var logger = provider.GetRequiredService<ILogger<RingTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();
        var batchTask = TestWait.WaitForBatchAsync(pipeline);

        logger.LogInformation("one");
        _ = await batchTask;

        var destination = new LogEntry[0];

        var exception = Assert.Throws<ArgumentException>(() => pipeline.CopyTo(destination));
        Assert.Equal("destination", exception.ParamName);
    }

    [Fact(Timeout = 5000)]
    public async Task EmptyPipeline_GetSnapshotAndCopyToReturnZero()
    {
        await using var provider = CreatePipeline(capacity: 3);
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();

        Assert.Equal(0, pipeline.Count);
        Assert.Equal(3, pipeline.Capacity);
        Assert.Empty(pipeline.GetSnapshot());

        var destination = new LogEntry[3];
        var copiedCount = pipeline.CopyTo(destination);

        Assert.Equal(0, copiedCount);
        Assert.All(destination, entry => Assert.Equal(default, entry));
    }

    [Fact(Timeout = 5000)]
    public async Task CopyTo_ReturnsExactlyStoredCountForCapacityEntryArray()
    {
        await using var provider = CreatePipeline(capacity: 2);
        var logger = provider.GetRequiredService<ILogger<RingTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();

        for (var index = 1; index <= 2; index++)
        {
            var batchTask = TestWait.WaitForBatchAsync(pipeline);
            logger.LogInformation("message-{Index}", index);
            _ = await batchTask;
        }

        var destination = new LogEntry[2];
        var copiedCount = pipeline.CopyTo(destination);

        Assert.Equal(2, copiedCount);
        Assert.Equal(["message-1", "message-2"], destination.Select(entry => entry.Message));
    }

    private static ServiceProvider CreatePipeline(int capacity)
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline(options =>
        {
            options.MaxCapacity = capacity;
            options.MaxBatchSize = 1;
            options.FlushInterval = TimeSpan.FromSeconds(10);
        }));

        return services.BuildServiceProvider();
    }

    private sealed class RingTestCategory {}
}
