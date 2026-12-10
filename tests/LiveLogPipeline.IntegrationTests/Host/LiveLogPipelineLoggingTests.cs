using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace LiveLogPipeline.IntegrationTests.Host;

public sealed class LiveLogPipelineLoggingTests
{
    [Fact]
    public async Task Logger_WhenRegisteredWithHost_DeliversEntryToPipeline()
    {
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
        IHost host = CreateHost(clock, logging =>
            logging.AddFilter("LiveLogPipeline.IntegrationTests", LogLevel.Trace));
        await using var lifetime = (IAsyncDisposable)host;
        await host.StartAsync();
        ILiveLogPipeline pipeline = host.Services.GetRequiredService<ILiveLogPipeline>();
        ILogger<LiveLogPipelineLoggingTests> logger =
            host.Services.GetRequiredService<ILogger<LiveLogPipelineLoggingTests>>();
        var received = new TaskCompletionSource<LogEntry[]>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.LogBatchReceived += args => received.TrySetResult(args.Entries.ToArray());
        var exception = new InvalidOperationException("test failure");
        var eventId = new EventId(42, "Example");

        logger.LogWarning(eventId, exception, "Request {RequestId}", 123);

        LogEntry entry = Assert.Single(await received.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(typeof(LiveLogPipelineLoggingTests).FullName, entry.Category);
        Assert.Equal(LogLevel.Warning, entry.LogLevel);
        Assert.Equal(eventId, entry.EventId);
        Assert.Equal(eventId.Name, entry.EventId.Name);
        Assert.Equal("Request 123", entry.Message);
        Assert.Same(exception, entry.Exception);
        Assert.Equal(clock.GetUtcNow(), entry.Timestamp);
        Assert.Equal([entry], pipeline.GetSnapshot());
        await host.StopAsync();
    }

    [Fact]
    public async Task Logger_WhenMelAndPipelineFiltersAreConfigured_DeliversOnlyMatchingEntries()
    {
        var clock = new FakeTimeProvider();
        IHost host = CreateHost(
            clock,
            logging =>
            {
                _ = logging.Services.Configure<LoggerFilterOptions>(options =>
                    {
                        options.Rules.Add(new LoggerFilterRule("LiveLog", "Allowed", LogLevel.Warning, null));
                        options.Rules.Add(new LoggerFilterRule("LiveLog", "Blocked", LogLevel.None, null));
                    });
            },
            options =>
            {
                options.MinLogLevel = LogLevel.Information;
                options.IncludedEventIds = [42];
            });
        await using var lifetime = (IAsyncDisposable)host;
        await host.StartAsync();
        ILiveLogPipeline pipeline = host.Services.GetRequiredService<ILiveLogPipeline>();
        ILoggerFactory factory = host.Services.GetRequiredService<ILoggerFactory>();
        ILogger allowed = factory.CreateLogger("Allowed.Category");
        ILogger blocked = factory.CreateLogger("Blocked.Category");
        var markerReceived = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.LogBatchReceived += args =>
        {
            if (args.Entries.Span[0].Message == "marker")
            {
                _ = markerReceived.TrySetResult();
            }
        };

        allowed.LogInformation(new EventId(42), "below MEL threshold");
        allowed.LogWarning(new EventId(43), "excluded EventId");
        blocked.LogCritical(new EventId(42), "blocked category");
        allowed.LogWarning(new EventId(42), "included");
        allowed.LogWarning(new EventId(42), "marker");
        await markerReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));

        LogEntry[] entries = pipeline.GetSnapshot();
        Assert.Equal(["included", "marker"], entries.Select(entry => entry.Message));
        Assert.All(entries, entry => Assert.Equal("Allowed.Category", entry.Category));
        await host.StopAsync();
    }

    [Fact]
    public async Task AddLiveLogPipeline_WhenCalledTwice_RegistersOneProvider()
    {
        var clock = new FakeTimeProvider();
        IHost host = CreateHost(
            clock,
            logging =>
            {
                _ = logging.AddFilter("LiveLogPipeline.IntegrationTests", LogLevel.Trace);
                _ = logging.AddLiveLogPipeline();
            });
        await using var lifetime = (IAsyncDisposable)host;
        await host.StartAsync();
        ILiveLogPipeline pipeline = host.Services.GetRequiredService<ILiveLogPipeline>();
        ILogger<LiveLogPipelineLoggingTests> logger =
            host.Services.GetRequiredService<ILogger<LiveLogPipelineLoggingTests>>();
        var markerReceived = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.LogBatchReceived += args =>
        {
            if (args.Entries.Span[0].Message == "marker")
            {
                _ = markerReceived.TrySetResult();
            }
        };

        logger.LogInformation("entry");
        logger.LogInformation("marker");
        await markerReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));

        _ = Assert.Single(host.Services.GetServices<ILoggerProvider>());
        Assert.Equal(["entry", "marker"], pipeline.GetSnapshot().Select(entry => entry.Message));
        await host.StopAsync();
    }

    private static IHost CreateHost(
        FakeTimeProvider clock,
        Action<ILoggingBuilder> configureFilters,
        Action<LiveLogPipelineOptions>? configureOptions = null)
    {
        return new HostBuilder()
            .ConfigureServices(services => services.AddSingleton<TimeProvider>(clock))
            .ConfigureLogging(logging =>
            {
                _ = logging.ClearProviders();
                _ = logging.SetMinimumLevel(LogLevel.None);
                configureFilters(logging);
                _ = logging.AddLiveLogPipeline(options =>
                {
                    options.MinimumRetainedEntryCount = 16;
                    options.MaxBatchSize = 1;
                    options.FlushInterval = TimeSpan.FromSeconds(10);
                    configureOptions?.Invoke(options);
                });
            })
            .Build();
    }
}
