using LiveLogPipeline.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LiveLogPipeline.Tests;

public sealed class PushDeliveryTests
{
    [Fact(Timeout = 5000)]
    public async Task SafePush_MultipleSubscribersReceiveAndExceptionsAreIsolated()
    {
        await using var provider = CreatePipeline();
        var logger = provider.GetRequiredService<ILogger<PushTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();
        var laterSubscriberCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        pipeline.LogBatchReceived += static _ =>
        {
            throw new InvalidOperationException("subscriber failure");
        };
        pipeline.LogBatchReceived += args =>
        {
            _ = Assert.Single(args.Entries.ToArray());
            _ = laterSubscriberCalled.TrySetResult();
        };

        logger.LogInformation("safe");

        await laterSubscriberCalled.Task;
    }

    [Fact(Timeout = 5000)]
    public async Task SafePush_UsesIndependentArraysForEachBatch()
    {
        await using var provider = CreatePipeline();
        var logger = provider.GetRequiredService<ILogger<PushTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();
        LogBatchEventArgs? firstArgs = null;
        var secondSubscriberCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        pipeline.LogBatchReceived += args =>
        {
            if (firstArgs is null)
            {
                firstArgs = args;
                return;
            }

            Assert.Equal("first", firstArgs.Value.Entries.Span[0].Message);
            Assert.Equal("second", args.Entries.Span[0].Message);
            _ = secondSubscriberCalled.TrySetResult();
        };

        var firstBatchTask = WaitForSafeHandlerAsync(pipeline, "first");
        logger.LogInformation("first");
        await firstBatchTask;
        logger.LogInformation("second");

        await secondSubscriberCalled.Task;
    }

    [Fact(Timeout = 5000)]
    public async Task SafePushRunsBeforeFastPush()
    {
        await using var provider = CreatePipeline();
        var logger = provider.GetRequiredService<ILogger<PushTestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();
        var callOrder = new List<string>();
        var fastCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        pipeline.LogBatchReceived += _ => callOrder.Add("safe");
        pipeline.LogBatchReceivedFast += entries =>
        {
            Assert.True(entries.Length > 0);
            callOrder.Add("fast");
            _ = fastCalled.TrySetResult();
        };

        logger.LogInformation("ordered");

        await fastCalled.Task;
        Assert.Equal(["safe", "fast"], callOrder);
    }

    [Fact(Timeout = 5000)]
    public async Task FastPush_PropagatesExceptionAndDoesNotInvokeLaterSubscriber()
    {
        await using var core = CreateCore(maxBatchSize: 1);
        var throwingSubscriberCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterSubscriberCalled = false;

        core.LogBatchReceivedFast += args =>
        {
            _ = throwingSubscriberCalled.TrySetResult();
            throw new InvalidOperationException("fast subscriber failure");
        };
        core.LogBatchReceivedFast += _ => laterSubscriberCalled = true;

        core.Enqueue(CreateEntry(1));

        await throwingSubscriberCalled.Task;
        Assert.False(laterSubscriberCalled);
    }

    private static ServiceProvider CreatePipeline()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline(options =>
        {
            options.MinLogLevel = LogLevel.Information;
            options.MaxBatchSize = 1;
            options.FlushInterval = TimeSpan.FromSeconds(10);
        }));

        return services.BuildServiceProvider();
    }

    private static LiveLogPipelineCore CreateCore(int maxBatchSize)
    {
        var options = Options.Create(new LiveLogPipelineOptions
        {
            MaxCapacity = 20,
            MaxBatchSize = maxBatchSize,
            FlushInterval = TimeSpan.FromSeconds(10),
            Mode = BatchMode.Periodic
        });
        var loggerFactory = new LiveLogPipelineCoreLoggerFactory(() => NullLoggerFactory.Instance);

        return new LiveLogPipelineCore(loggerFactory, options, TimeProvider.System);
    }

    private static async Task WaitForSafeHandlerAsync(ILiveLogPipeline pipeline, string message)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<LogBatchEventArgs> handler = args =>
        {
            if (args.Entries.Span[0].Message == message)
            {
                _ = completion.TrySetResult();
            }
        };

        pipeline.LogBatchReceived += handler;
        try
        {
            await completion.Task;
        }
        finally
        {
            pipeline.LogBatchReceived -= handler;
        }
    }

    private static LogEntry CreateEntry(int index)
    {
        return new LogEntry(
            SequenceId: 0,
            Timestamp: DateTimeOffset.UtcNow,
            LogLevel: LogLevel.Information,
            EventId: new EventId(index),
            Category: "PushTest",
            Message: $"entry-{index}",
            Exception: null,
            ManagedThreadId: Environment.CurrentManagedThreadId);
    }

    private sealed class PushTestCategory { }
}
