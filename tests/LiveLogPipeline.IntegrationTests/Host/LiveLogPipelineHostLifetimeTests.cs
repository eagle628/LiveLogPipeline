using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace LiveLogPipeline.IntegrationTests.Host;

[CollectionDefinition("Host lifetime", DisableParallelization = true)]
public sealed class HostLifetimeCollection
{
}

[Collection("Host lifetime")]
public sealed class LiveLogPipelineHostLifetimeTests
{
    [Fact(Timeout = 30_000)]
    public async Task HostDispose_DuringNotification_WaitsForInFlightDelivery()
    {
        IHost host = new HostBuilder()
            .ConfigureLogging(logging =>
            {
                _ = logging.ClearProviders();
                _ = logging.SetMinimumLevel(LogLevel.None);
                _ = logging.AddFilter("LiveLogPipeline.IntegrationTests", LogLevel.Information);
                _ = logging.AddLiveLogPipeline(options =>
                {
                    options.MinimumRetainedEntryCount = 4;
                    options.MaxBatchSize = 1;
                    options.FlushInterval = TimeSpan.FromSeconds(10);
                });
            })
            .Build();
        using var releaseCallback = new ManualResetEventSlim();
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool callbackReleased = false;
        Task? disposer = null;
        try
        {
            await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
            ILiveLogPipeline pipeline = host.Services.GetRequiredService<ILiveLogPipeline>();
            ILogger<LiveLogPipelineHostLifetimeTests> logger =
                host.Services.GetRequiredService<ILogger<LiveLogPipelineHostLifetimeTests>>();
            pipeline.LogBatchReceived += args =>
            {
                _ = callbackStarted.TrySetResult();
                callbackReleased = releaseCallback.Wait(TimeSpan.FromSeconds(10));
            };
            logger.LogInformation("in flight");
            await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

            disposer = Task.Factory.StartNew(() =>
            {
                disposeStarted.SetResult();
                host.Dispose();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(disposer.IsCompleted);
        }
        finally
        {
            releaseCallback.Set();
            if (disposer is not null)
            {
                await disposer.WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                host.Dispose();
            }
        }

        Assert.True(callbackReleased);
    }

    [Fact(Timeout = 30_000)]
    public async Task Host_WhenStoppedAndDisposed_StopsPipelineDeliveryAndClearsEntries()
    {
        var clock = new FakeTimeProvider();
        IHost host = new HostBuilder()
            .ConfigureServices(services => services.AddSingleton<TimeProvider>(clock))
            .ConfigureLogging(logging =>
            {
                _ = logging.ClearProviders();
                _ = logging.SetMinimumLevel(LogLevel.None);
                _ = logging.AddFilter("LiveLogPipeline.IntegrationTests", LogLevel.Information);
                _ = logging.AddLiveLogPipeline(options =>
                {
                    options.MinimumRetainedEntryCount = 16;
                    options.MaxBatchSize = 1;
                    options.FlushInterval = TimeSpan.FromSeconds(10);
                });
            })
            .Build();
        ILiveLogPipeline pipeline;
        ILogger<LiveLogPipelineHostLifetimeTests> logger;
        int notifications = 0;
        await using ((IAsyncDisposable)host)
        {
            await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
            pipeline = host.Services.GetRequiredService<ILiveLogPipeline>();
            logger = host.Services.GetRequiredService<ILogger<LiveLogPipelineHostLifetimeTests>>();
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pipeline.LogBatchReceived += args =>
            {
                _ = Interlocked.Increment(ref notifications);
                if (args.Entries.Span[0].Message == "before stop")
                {
                    _ = received.TrySetResult();
                }
            };
            logger.LogInformation("before stop");
            await received.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        int notificationsAfterDispose = Volatile.Read(ref notifications);
        Assert.Equal(1, notificationsAfterDispose);
        Assert.Empty(pipeline.GetSnapshot());
        logger.LogInformation("after dispose");
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(notificationsAfterDispose, Volatile.Read(ref notifications));
        Assert.Empty(pipeline.GetSnapshot());
    }
}
