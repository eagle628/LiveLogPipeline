using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LiveLogPipeline.IntegrationTests.Components;

public sealed class LiveLogPipelineScopeTests
{
    [Fact]
    public async Task NestedScopes_WhenDisposedOutOfOrder_RouteOnlyToActiveScopeAndRoot()
    {
        await using ServiceProvider provider = CreateProvider();
        ILiveLogPipeline root = provider.GetRequiredService<ILiveLogPipeline>();
        ILogger<LiveLogPipelineScopeTests> logger = provider.GetRequiredService<ILogger<LiveLogPipelineScopeTests>>();
        var rootEntries = new ConcurrentQueue<LogEntry>();
        root.LogBatchReceived += args => rootEntries.Enqueue(args.Entries.Span[0]);
        await using AsyncServiceScope firstScope = provider.CreateAsyncScope();
        IScopedLiveLogPipeline first = firstScope.ServiceProvider.GetRequiredService<IScopedLiveLogPipeline>();
        var firstEntries = new ConcurrentQueue<LogEntry>();
        first.LogBatchReceived += args => firstEntries.Enqueue(args.Entries.Span[0]);
        Task firstReceived = WaitForMessage(first, "first");
        logger.LogInformation("first");
        await firstReceived.WaitAsync(TimeSpan.FromSeconds(10));

        await using AsyncServiceScope secondScope = provider.CreateAsyncScope();
        IScopedLiveLogPipeline second = secondScope.ServiceProvider.GetRequiredService<IScopedLiveLogPipeline>();
        var secondEntries = new ConcurrentQueue<LogEntry>();
        second.LogBatchReceived += args => secondEntries.Enqueue(args.Entries.Span[0]);
        Task secondReceived = WaitForMessage(second, "second");
        logger.LogInformation("second");
        await secondReceived.WaitAsync(TimeSpan.FromSeconds(10));

        await firstScope.DisposeAsync();
        Task stillSecondReceived = WaitForMessage(second, "second after first dispose");
        logger.LogInformation("second after first dispose");
        await stillSecondReceived.WaitAsync(TimeSpan.FromSeconds(10));
        await secondScope.DisposeAsync();
        Task marker = WaitForMessage(root, "marker");
        logger.LogInformation("root only");
        logger.LogInformation("marker");
        await marker.WaitAsync(TimeSpan.FromSeconds(10));

        LogEntry[] rootSnapshot = rootEntries.ToArray();
        Assert.Equal(["first", "second", "second after first dispose", "root only", "marker"],
            rootSnapshot.Select(entry => entry.Message));
        Assert.Equal([rootSnapshot[0]], firstEntries.ToArray());
        Assert.Equal([rootSnapshot[1], rootSnapshot[2]], secondEntries.ToArray());
        Assert.Empty(first.GetSnapshot());
        Assert.Empty(second.GetSnapshot());
    }

    [Fact]
    public async Task DisposedScope_InInheritedChildFlow_RoutesLaterLogOnlyToRoot()
    {
        await using ServiceProvider provider = CreateProvider();
        ILiveLogPipeline root = provider.GetRequiredService<ILiveLogPipeline>();
        ILogger<LiveLogPipelineScopeTests> logger = provider.GetRequiredService<ILogger<LiveLogPipelineScopeTests>>();
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        IScopedLiveLogPipeline scoped = scope.ServiceProvider.GetRequiredService<IScopedLiveLogPipeline>();
        var scopedEntries = new ConcurrentQueue<LogEntry>();
        scoped.LogBatchReceived += args => scopedEntries.Enqueue(args.Entries.Span[0]);
        Task childBeforeDispose = WaitForMessage(scoped, "child before dispose");
        var childReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task child = Task.Run(async () =>
        {
            logger.LogInformation("child before dispose");
            childReady.SetResult();
            await releaseChild.Task.WaitAsync(TimeSpan.FromSeconds(10));
            logger.LogInformation("child after dispose");
        });

        try
        {
            await childReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await childBeforeDispose.WaitAsync(TimeSpan.FromSeconds(10));
            await scope.DisposeAsync();
        }
        finally
        {
            _ = releaseChild.TrySetResult();
        }

        await child.WaitAsync(TimeSpan.FromSeconds(10));
        Task marker = WaitForMessage(root, "marker");
        logger.LogInformation("marker");
        await marker.WaitAsync(TimeSpan.FromSeconds(10));

        LogEntry[] rootEntries = root.GetSnapshot();
        Assert.Equal(["child before dispose", "child after dispose", "marker"],
            rootEntries.Select(entry => entry.Message));
        Assert.Equal(rootEntries[0], Assert.Single(scopedEntries));
        Assert.Empty(scoped.GetSnapshot());
    }

    private static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(logging =>
        {
            _ = logging.SetMinimumLevel(LogLevel.Trace);
            _ = logging.AddLiveLogPipeline(options =>
            {
                options.MinimumRetainedEntryCount = 16;
                options.MaxBatchSize = 1;
                options.FlushInterval = TimeSpan.FromSeconds(10);
            });
        });
        return services.BuildServiceProvider();
    }

    private static Task WaitForMessage(ILiveLogPipeline pipeline, string message)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.LogBatchReceived += args =>
        {
            if (args.Entries.Span[0].Message == message)
            {
                _ = completion.TrySetResult();
            }
        };
        return completion.Task;
    }
}
