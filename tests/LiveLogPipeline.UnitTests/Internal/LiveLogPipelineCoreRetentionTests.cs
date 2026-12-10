using LiveLogPipeline.Internal;
using Microsoft.Extensions.Options;

namespace LiveLogPipeline.UnitTests.Internal;

[CollectionDefinition("Retention tests", DisableParallelization = true)]
public sealed class LiveLogPipelineCoreRetentionTestCollection
{
}

[Collection("Retention tests")]
public sealed class LiveLogPipelineCoreRetentionTests
{
    private const int CONCURRENT_WRITER_COUNT = 4;
    private const int CONCURRENT_PUSH_COUNT = 1000;
    private const int CONCURRENT_TEST_TIMEOUT_MS = 60_000;

    [Fact]
    public void Constructor_WhenCreated_CountIsZero()
    {
        using var pipeline = CreatePipeline();

        Assert.Equal(0, pipeline.Count);
    }

    [Fact]
    public void GetSnapshot_WhenEmpty_ReturnsEmptyArray()
    {
        using var pipeline = CreatePipeline();

        LogEntry[] snapshot = pipeline.GetSnapshot();

        Assert.Empty(snapshot);
    }

    [Fact]
    public void CopyTo_WhenEmpty_ReturnsZero()
    {
        using var pipeline = CreatePipeline();
        LogEntry[] destination = new LogEntry[1];

        int copiedCount = pipeline.CopyTo(destination);

        Assert.Equal(0, copiedCount);
    }

    [Fact]
    public void CopyTo_WhenEmptyAndDestinationIsEmpty_ReturnsZero()
    {
        using var pipeline = CreatePipeline();

        int copiedCount = pipeline.CopyTo([]);

        Assert.Equal(0, copiedCount);
    }

    [Fact]
    public void Constructor_UsesRoundedCapacity()
    {
        using var pipeline = CreatePipeline(3);

        Assert.Equal(4, pipeline.Capacity);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 4)]
    [InlineData(5, 8)]
    [InlineData(1000, 1024)]
    [InlineData(1024, 1024)]
    [InlineData(1025, 2048)]
    [InlineData(536870912, 536870912)]
    [InlineData(536870913, 1073741824)]
    [InlineData(1073741824, 1073741824)]
    public void RoundUpToPowerOfTwo_ReturnsExpectedCapacity(
        int minimumRetainedEntryCount,
        int expectedCapacity)
    {
        int capacity = LiveLogPipelineCore.RoundUpToPowerOfTwo(
            minimumRetainedEntryCount);

        Assert.Equal(expectedCapacity, capacity);
    }

    [Fact]
    public void Push_WhenBufferHasRoom_RetainsAllEntriesInOrder()
    {
        using var pipeline = CreatePipeline(4);

        PushEntries(pipeline, 0, 3);

        Assert.Equal(3, pipeline.Count);
        Assert.Equal([0L, 1L, 2L], GetSequenceIds(pipeline.GetSnapshot()));
    }

    [Fact]
    public void Push_WhenBufferReachesCapacity_RetainsAllEntriesInOrder()
    {
        using var pipeline = CreatePipeline(4);

        PushEntries(pipeline, 0, 4);

        Assert.Equal(4, pipeline.Count);
        Assert.Equal([0L, 1L, 2L, 3L], GetSequenceIds(pipeline.GetSnapshot()));
    }

    [Fact]
    public void Push_WhenBufferExceedsCapacity_DropsOldestEntry()
    {
        using var pipeline = CreatePipeline(4);

        PushEntries(pipeline, 0, 5);

        Assert.Equal(4, pipeline.Count);
        Assert.Equal([1L, 2L, 3L, 4L], GetSequenceIds(pipeline.GetSnapshot()));
    }

    [Fact]
    public void Push_WhenBufferExceedsCapacityByMultipleEntries_KeepsNewestEntries()
    {
        using var pipeline = CreatePipeline(4);

        PushEntries(pipeline, 0, 7);

        Assert.Equal(4, pipeline.Count);
        Assert.Equal([3L, 4L, 5L, 6L], GetSequenceIds(pipeline.GetSnapshot()));
    }

    [Fact]
    public void Push_WhenBufferWrapsOnce_ReturnsEntriesInChronologicalOrder()
    {
        using var pipeline = CreatePipeline(4);

        PushEntries(pipeline, 0, 6);

        Assert.Equal([2L, 3L, 4L, 5L], GetSequenceIds(pipeline.GetSnapshot()));
    }

    [Fact]
    public void Push_WhenBufferWrapsMultipleTimes_KeepsNewestCapacityEntries()
    {
        using var pipeline = CreatePipeline(4);

        PushEntries(pipeline, 0, 13);

        Assert.Equal(4, pipeline.Count);
        Assert.Equal([9L, 10L, 11L, 12L], GetSequenceIds(pipeline.GetSnapshot()));
    }

    [Fact]
    public void GetSnapshot_ReturnsEntriesWithAllFieldsPreserved()
    {
        using var pipeline = CreatePipeline();
        var exception = new InvalidOperationException("Test exception");
        var expected = new LogEntry(
            42,
            new DateTimeOffset(2026, 12, 7, 22, 45, 23, TimeSpan.FromHours(9)),
            Microsoft.Extensions.Logging.LogLevel.Warning,
            new Microsoft.Extensions.Logging.EventId(7, "Seven"),
            "Test.Category",
            "Test message",
            exception,
            123);

        pipeline.Push(expected);

        LogEntry actual = Assert.Single(pipeline.GetSnapshot());
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void GetSnapshot_ReturnsIndependentArray()
    {
        using var pipeline = CreatePipeline();
        pipeline.Push(CreateEntry(1));

        LogEntry[] first = pipeline.GetSnapshot();
        LogEntry[] second = pipeline.GetSnapshot();

        Assert.NotSame(first, second);
    }

    [Fact]
    public void GetSnapshot_AfterReturnedSnapshotIsChanged_InternalBufferIsUnchanged()
    {
        using var pipeline = CreatePipeline();
        pipeline.Push(CreateEntry(1));
        LogEntry[] snapshot = pipeline.GetSnapshot();

        snapshot[0] = CreateEntry(99);

        Assert.Equal([CreateEntry(1)], pipeline.GetSnapshot());
    }

    [Fact]
    public void GetSnapshot_AfterSubsequentPush_PreviousSnapshotIsUnchanged()
    {
        using var pipeline = CreatePipeline();
        pipeline.Push(CreateEntry(1));
        LogEntry[] snapshot = pipeline.GetSnapshot();

        pipeline.Push(CreateEntry(2));

        Assert.Equal([CreateEntry(1)], snapshot);
    }

    [Fact]
    public void GetSnapshot_WhenBufferIsFullAndTopIsZero_ReturnsChronologicalOrder()
    {
        using var pipeline = CreatePipeline(4);
        PushEntries(pipeline, 0, 4);

        LogEntry[] snapshot = pipeline.GetSnapshot();

        Assert.Equal([0L, 1L, 2L, 3L], GetSequenceIds(snapshot));
    }

    [Fact]
    public void GetSnapshot_WhenBufferIsFullAndWrapped_ReturnsChronologicalOrder()
    {
        using var pipeline = CreatePipeline(4);
        PushEntries(pipeline, 0, 7);

        LogEntry[] snapshot = pipeline.GetSnapshot();

        Assert.Equal([3L, 4L, 5L, 6L], GetSequenceIds(snapshot));
    }

    [Fact]
    public void CopyTo_WhenDestinationIsSmallerThanCount_ThrowsArgumentException()
    {
        using var pipeline = CreatePipeline();
        PushEntries(pipeline, 0, 2);
        LogEntry[] destination = new LogEntry[1];

        ArgumentException exception = Assert.Throws<ArgumentException>(
            () => pipeline.CopyTo(destination));

        Assert.Equal("destination", exception.ParamName);
    }

    [Fact]
    public void CopyTo_WhenDestinationMatchesCount_CopiesAllEntries()
    {
        using var pipeline = CreatePipeline();
        PushEntries(pipeline, 0, 3);
        LogEntry[] destination = new LogEntry[3];

        int copiedCount = pipeline.CopyTo(destination);

        Assert.Equal(3, copiedCount);
        Assert.Equal([0L, 1L, 2L], GetSequenceIds(destination));
    }

    [Fact]
    public void CopyTo_WhenDestinationIsLargerThanCount_LeavesUnusedSpaceUnchanged()
    {
        using var pipeline = CreatePipeline();
        PushEntries(pipeline, 0, 2);
        var sentinel = CreateEntry(99);
        LogEntry[] destination = [sentinel, sentinel, sentinel, sentinel];

        int copiedCount = pipeline.CopyTo(destination);

        Assert.Equal(2, copiedCount);
        Assert.Equal([0L, 1L], GetSequenceIds(destination[..copiedCount]));
        Assert.Equal([sentinel, sentinel], destination[copiedCount..]);
    }

    [Fact]
    public void CopyTo_WhenBufferIsFullAndTopIsZero_CopiesChronologicalOrder()
    {
        using var pipeline = CreatePipeline(4);
        PushEntries(pipeline, 0, 4);
        LogEntry[] destination = new LogEntry[4];

        int copiedCount = pipeline.CopyTo(destination);

        Assert.Equal(4, copiedCount);
        Assert.Equal([0L, 1L, 2L, 3L], GetSequenceIds(destination));
    }

    [Fact]
    public void CopyTo_WhenBufferIsFullAndWrapped_CopiesChronologicalOrder()
    {
        using var pipeline = CreatePipeline(4);
        PushEntries(pipeline, 0, 7);
        LogEntry[] destination = new LogEntry[4];

        int copiedCount = pipeline.CopyTo(destination);

        Assert.Equal(4, copiedCount);
        Assert.Equal([3L, 4L, 5L, 6L], GetSequenceIds(destination));
    }

    [Fact]
    public void CopyTo_ReturnsSameEntriesAsSnapshot()
    {
        using var pipeline = CreatePipeline(4);
        PushEntries(pipeline, 0, 6);
        LogEntry[] destination = new LogEntry[pipeline.Count];

        int copiedCount = pipeline.CopyTo(destination);

        Assert.Equal(destination.Length, copiedCount);
        Assert.Equal(pipeline.GetSnapshot(), destination);
    }

    [Fact]
    public void Dispose_ClearsRetainedEntries()
    {
        var pipeline = CreatePipeline();
        PushEntries(pipeline, 0, 3);

        pipeline.Dispose();

        Assert.Equal(0, pipeline.Count);
        Assert.Empty(pipeline.GetSnapshot());
    }

    [Fact]
    public void Dispose_WhenCalledMultipleTimes_DoesNotThrow()
    {
        var pipeline = CreatePipeline();
        PushEntries(pipeline, 0, 3);

        Exception? exception = Record.Exception(() =>
        {
            pipeline.Dispose();
            pipeline.Dispose();
        });

        Assert.Null(exception);
    }

    [Fact]
    public void Push_AfterDispose_DoesNotRetainEntry()
    {
        var pipeline = CreatePipeline();
        PushEntries(pipeline, 0, 2);
        pipeline.Dispose();

        pipeline.Push(CreateEntry(2));

        Assert.Equal(0, pipeline.Count);
        Assert.Empty(pipeline.GetSnapshot());
    }

    [Fact]
    public void CopyTo_AfterDispose_ReturnsZero()
    {
        var pipeline = CreatePipeline();
        PushEntries(pipeline, 0, 2);
        pipeline.Dispose();
        LogEntry[] destination = [CreateEntry(99), CreateEntry(99)];

        int copiedCount = pipeline.CopyTo(destination);

        Assert.Equal(0, copiedCount);
        Assert.All(destination, entry => Assert.Equal(CreateEntry(99), entry));
    }

    [Fact(Timeout = CONCURRENT_TEST_TIMEOUT_MS)]
    public async Task ConcurrentPush_AlwaysKeepsCountWithinCapacity()
    {
        using var pipeline = CreatePipeline(4);

        await RunConcurrentPushes(
            pipeline,
            () => Assert.InRange(pipeline.Count, 0, pipeline.Capacity));

        Assert.Equal(pipeline.Capacity, pipeline.Count);
    }

    [Fact(Timeout = CONCURRENT_TEST_TIMEOUT_MS)]
    public async Task GetSnapshot_DuringConcurrentPush_ReturnsConsistentSnapshot()
    {
        using var pipeline = CreatePipeline(4);

        await RunConcurrentPushes(
            pipeline,
            () => AssertSnapshotIsConsistent(pipeline.GetSnapshot(), pipeline.Capacity));
    }

    [Fact(Timeout = CONCURRENT_TEST_TIMEOUT_MS)]
    public async Task CopyTo_DuringConcurrentPush_ReturnsConsistentSnapshot()
    {
        using var pipeline = CreatePipeline(4);

        await RunConcurrentPushes(pipeline, () =>
        {
            LogEntry[] destination = new LogEntry[pipeline.Capacity];

            int copiedCount = pipeline.CopyTo(destination);

            Assert.InRange(copiedCount, 0, pipeline.Capacity);
            AssertSnapshotIsConsistent(destination[..copiedCount], pipeline.Capacity);
        });
    }

    private static async Task RunConcurrentPushes(
        LiveLogPipelineCore pipeline,
        Action assertAfterPush)
    {
        using var barrier = new Barrier(CONCURRENT_WRITER_COUNT);
        using var cancellation = new CancellationTokenSource();

        Task[] writers = Enumerable.Range(0, CONCURRENT_WRITER_COUNT)
            .Select(worker => Task.Factory.StartNew(() =>
            {
                try
                {
                    long firstSequenceId = (long)worker * CONCURRENT_PUSH_COUNT;
                    for (int i = 0; i < CONCURRENT_PUSH_COUNT; i++)
                    {
                        LogEntry entry = CreateEntry(firstSequenceId + i);
                        if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30), cancellation.Token))
                        {
                            throw new TimeoutException("Timed out waiting for concurrent writers.");
                        }

                        pipeline.Push(entry);
                        assertAfterPush();
                    }
                }
                catch
                {
                    cancellation.Cancel();
                    throw;
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))
            .ToArray();

        await Task.WhenAll(writers);
    }

    private static void AssertSnapshotIsConsistent(
        LogEntry[] snapshot,
        int capacity)
    {
        Assert.InRange(snapshot.Length, 0, capacity);
        Assert.Equal(
            snapshot.Length,
            snapshot.Select(entry => entry.SequenceId).Distinct().Count());
        Assert.All(
            snapshot,
            entry => Assert.Equal(CreateEntry(entry.SequenceId), entry));
    }

    private static LiveLogPipelineCore CreatePipeline(
        int minimumRetainedEntryCount = 4)
    {
        var options = Options.Create(new LiveLogPipelineOptions
        {
            MinimumRetainedEntryCount = minimumRetainedEntryCount,
            MaxBatchSize = 100,
            FlushInterval = Timeout.InfiniteTimeSpan,
        });

        return new LiveLogPipelineCore(options, TimeProvider.System);
    }

    private static void PushEntries(
        LiveLogPipelineCore pipeline,
        long firstSequenceId,
        int count)
    {
        for (long sequenceId = firstSequenceId;
            sequenceId < firstSequenceId + count;
            sequenceId++)
        {
            pipeline.Push(new LogEntry(
                sequenceId,
                DateTimeOffset.UnixEpoch.AddTicks(sequenceId),
                Microsoft.Extensions.Logging.LogLevel.Information,
                new Microsoft.Extensions.Logging.EventId((int)sequenceId),
                "TestCategory",
                $"Message {sequenceId}"));
        }
    }

    private static LogEntry CreateEntry(long sequenceId)
    {
        return new LogEntry(
            sequenceId,
            DateTimeOffset.UnixEpoch.AddTicks(sequenceId),
            Microsoft.Extensions.Logging.LogLevel.Information,
            new Microsoft.Extensions.Logging.EventId((int)sequenceId),
            "TestCategory",
            $"Message {sequenceId}");
    }

    private static long[] GetSequenceIds(LogEntry[] entries)
    {
        return entries.Select(entry => entry.SequenceId).ToArray();
    }
}
