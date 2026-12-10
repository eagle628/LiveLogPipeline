using LiveLogPipeline.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LiveLogPipeline.UnitTests.Internal;

[CollectionDefinition("Concurrent disposal", DisableParallelization = true)]
public sealed class ConcurrentDisposalCollection
{
}

[Collection("Concurrent disposal")]
public sealed class LiveLogPipelineCoreConcurrentDisposeTests
{
    [Fact(Timeout = 30_000)]
    public async Task Dispose_DuringPush_StopsNotificationsAndClearsEntries()
    {
        using var pipeline = new LiveLogPipelineCore(
            Options.Create(new LiveLogPipelineOptions
            {
                MinimumRetainedEntryCount = 16,
                MaxBatchSize = 1,
                FlushInterval = Timeout.InfiniteTimeSpan,
            }),
            TimeProvider.System);
        using var barrier = new Barrier(2);
        int disposed = 0;
        int callbacks = 0;
        int callbacksAfterDispose = 0;
        pipeline.LogBatchReceived += args =>
        {
            _ = Interlocked.Increment(ref callbacks);
            if (Volatile.Read(ref disposed) != 0)
            {
                _ = Interlocked.Increment(ref callbacksAfterDispose);
            }
        };
        Task writer = Task.Factory.StartNew(() =>
        {
            pipeline.Push(new LogEntry(
                0, DateTimeOffset.UnixEpoch, LogLevel.Information,
                new EventId(0), "TestCategory", "Message 0"));
            WaitAtBarrier(barrier);
            for (int i = 1; i < 1000; i++)
            {
                pipeline.Push(new LogEntry(
                    i, DateTimeOffset.UnixEpoch, LogLevel.Information,
                    new EventId(i), "TestCategory", $"Message {i}"));
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task disposer = Task.Factory.StartNew(() =>
        {
            WaitAtBarrier(barrier);
            pipeline.Dispose();
            Volatile.Write(ref disposed, 1);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Task.WhenAll(writer, disposer).WaitAsync(TimeSpan.FromSeconds(20));
        pipeline.Push(new LogEntry(1001, DateTimeOffset.UnixEpoch, LogLevel.Information,
            new EventId(1001), "TestCategory", "after dispose"));

        Assert.True(callbacks > 0);
        Assert.Equal(0, callbacksAfterDispose);
        Assert.Equal(0, pipeline.Count);
        Assert.Empty(pipeline.GetSnapshot());
    }

    [Fact(Timeout = 30_000)]
    public async Task Dispose_DuringNotification_WaitsForCallbackToComplete()
    {
        using var pipeline = new LiveLogPipelineCore(
            Options.Create(new LiveLogPipelineOptions
            {
                MinimumRetainedEntryCount = 4,
                MaxBatchSize = 1,
                FlushInterval = Timeout.InfiniteTimeSpan,
            }),
            TimeProvider.System);
        using var releaseCallback = new ManualResetEventSlim();
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool callbackReleased = false;
        pipeline.LogBatchReceived += args =>
        {
            _ = callbackStarted.TrySetResult();
            callbackReleased = releaseCallback.Wait(TimeSpan.FromSeconds(10));
        };
        Task writer = Task.Factory.StartNew(() =>
            pipeline.Push(new LogEntry(1, DateTimeOffset.UnixEpoch, LogLevel.Information,
                new EventId(1), "TestCategory", "message")),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task? disposer = null;
        try
        {
            await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            disposer = Task.Factory.StartNew(() =>
            {
                disposeStarted.SetResult();
                pipeline.Dispose();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(disposer.IsCompleted);
        }
        finally
        {
            releaseCallback.Set();
            await writer.WaitAsync(TimeSpan.FromSeconds(10));
            if (disposer is not null)
            {
                await disposer.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        Assert.True(callbackReleased);
        Assert.Empty(pipeline.GetSnapshot());
    }

    private static void WaitAtBarrier(Barrier barrier)
    {
        if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("Timed out waiting for concurrent push and disposal.");
        }
    }
}
