using LiveLogPipeline.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LiveLogPipeline.UnitTests.Internal;

public sealed class LiveLogRouterTests
{
    [Fact]
    public async Task Push_RoutesToRootAndMatchingScopeWithSharedSequenceIds()
    {
        using var root = CreatePipeline();
        using var first = CreatePipeline();
        using var second = CreatePipeline();
        using var router = new LiveLogRouter(root);
        router.Register(1, first);
        router.Register(2, second);
        Task marker = WaitForMarker(root);

        router.Push(CreateEnvelope("root", null));
        router.Push(CreateEnvelope("first", 1));
        router.Push(CreateEnvelope("unknown", 99));
        router.Push(CreateEnvelope("second", 2));
        router.Push(CreateEnvelope("marker", null));
        await marker.WaitAsync(TimeSpan.FromSeconds(10));

        LogEntry[] rootEntries = root.GetSnapshot();
        Assert.Equal(["root", "first", "unknown", "second", "marker"],
            rootEntries.Select(entry => entry.Message));
        Assert.True(rootEntries.Zip(rootEntries.Skip(1), (a, b) => a.SequenceId < b.SequenceId).All(value => value));
        Assert.Equal(rootEntries[1], Assert.Single(first.GetSnapshot()));
        Assert.Equal(rootEntries[3], Assert.Single(second.GetSnapshot()));
    }

    [Fact]
    public async Task Unregister_StopsRoutingToScopeButNotRoot()
    {
        using var root = CreatePipeline();
        using var scoped = CreatePipeline();
        using var router = new LiveLogRouter(root);
        router.Register(1, scoped);
        router.Unregister(1);
        Task marker = WaitForMarker(root);

        router.Push(CreateEnvelope("after unregister", 1));
        router.Push(CreateEnvelope("marker", null));
        await marker.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["after unregister", "marker"], root.GetSnapshot().Select(entry => entry.Message));
        Assert.Empty(scoped.GetSnapshot());
    }

    [Fact]
    public async Task Push_WhenRetentionWraps_KeepsNewestSequenceIdsInOrder()
    {
        using var root = CreatePipeline(4);
        using var router = new LiveLogRouter(root);
        Task marker = WaitForMarker(root);

        for (int i = 0; i < 7; i++)
        {
            router.Push(CreateEnvelope($"entry {i}", null));
        }
        router.Push(CreateEnvelope("marker", null));
        await marker.WaitAsync(TimeSpan.FromSeconds(10));

        LogEntry[] entries = root.GetSnapshot();
        Assert.Equal(["entry 4", "entry 5", "entry 6", "marker"],
            entries.Select(entry => entry.Message));
        Assert.True(entries[0].SequenceId > 0);
        Assert.True(entries.Zip(entries.Skip(1), (a, b) => a.SequenceId < b.SequenceId).All(value => value));
    }

    [Fact]
    public void Register_WhenScopeIdAlreadyExists_Throws()
    {
        using var root = CreatePipeline();
        using var scoped = CreatePipeline();
        using var router = new LiveLogRouter(root);
        router.Register(1, scoped);

        _ = Assert.Throws<InvalidOperationException>(() => router.Register(1, scoped));
    }

    [Fact]
    public async Task Dispose_AfterProcessing_StopsFurtherDelivery()
    {
        using var root = CreatePipeline();
        var router = new LiveLogRouter(root);
        Task marker = WaitForMarker(root);
        router.Push(CreateEnvelope("marker", null));
        await marker.WaitAsync(TimeSpan.FromSeconds(10));

        router.Dispose();
        router.Push(CreateEnvelope("after dispose", null));

        Assert.Equal(["marker"], root.GetSnapshot().Select(entry => entry.Message));
    }

    private static Task WaitForMarker(LiveLogPipelineCore pipeline)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.LogBatchReceived += args =>
        {
            if (args.Entries.Span[0].Message == "marker")
            {
                _ = completion.TrySetResult();
            }
        };
        return completion.Task;
    }

    private static LiveLogPipelineCore CreatePipeline(int capacity = 16)
    {
        return new LiveLogPipelineCore(
            Options.Create(new LiveLogPipelineOptions
            {
                MinimumRetainedEntryCount = capacity,
                MaxBatchSize = 1,
                FlushInterval = Timeout.InfiniteTimeSpan,
            }),
            TimeProvider.System);
    }

    private static LogEnvelope CreateEnvelope(string message, long? scopeId)
    {
        return new LogEnvelope(
            DateTimeOffset.UnixEpoch,
            LogLevel.Information,
            new EventId(7, "Example"),
            "TestCategory",
            message,
            scopeId);
    }
}
