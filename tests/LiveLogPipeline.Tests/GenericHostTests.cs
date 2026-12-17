using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using LiveLogPipeline.Internal;

namespace LiveLogPipeline.Tests;

public sealed class GenericHostTests
{
    [Fact(Timeout = 5000)]
    public async Task Host_StartAndStop_RegistersAndDisposesPipeline()
    {
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddLogging(logging => logging.AddLiveLogPipeline(options =>
        {
            options.MaxCapacity = 20;
            options.MaxBatchSize = 1;
        }));

        var host = builder.Build();
        await host.StartAsync();

        var pipeline = host.Services.GetRequiredService<ILiveLogPipeline>();
        var logger = host.Services.GetRequiredService<ILogger<HostTestCategory>>();
        Assert.Equal(20, pipeline.Capacity);

        logger.LogInformation("host-message");
        await WaitForSnapshotMessageAsync(pipeline, "host-message");

        Assert.Contains(pipeline.GetSnapshot(), entry => entry.Message == "host-message");

        await host.StopAsync();
        await DisposeHostAsync(host);
        var asyncPipeline = Assert.IsAssignableFrom<IAsyncDisposable>(pipeline);
        await asyncPipeline.DisposeAsync();
        var core = Assert.IsAssignableFrom<LiveLogPipelineCore>(pipeline);
        Assert.True(core.IsDisposed);

        logger.LogInformation("post-dispose-message");
    }

    [Fact(Timeout = 5000)]
    public async Task Host_CoexistsWithCustomLoggingProvider()
    {
        var capturingProvider = new CapturingLoggerProvider();
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddLogging(logging =>
        {
            _ = logging.ClearProviders();
            _ = logging.AddProvider(capturingProvider);
            _ = logging.AddLiveLogPipeline(options =>
            {
                options.MaxBatchSize = 1;
            });
        });

        var host = builder.Build();
        await host.StartAsync();

        var logger = host.Services.GetRequiredService<ILogger<HostTestCategory>>();
        var pipeline = host.Services.GetRequiredService<ILiveLogPipeline>();

        logger.LogInformation("both-providers");
        await WaitForSnapshotMessageAsync(pipeline, "both-providers");

        Assert.Contains("both-providers", pipeline.GetSnapshot().Select(entry => entry.Message));
        Assert.Contains("both-providers", capturingProvider.Messages);

        await host.StopAsync();
        await DisposeHostAsync(host);
    }

    private static async Task WaitForSnapshotMessageAsync(ILiveLogPipeline pipeline, string message)
    {
        while (!pipeline.GetSnapshot().Any(entry => entry.Message == message))
        {
            await Task.Delay(10);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task Host_ReadsLoggingLiveLogPipelineOptionsSection()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["Logging:LiveLogPipeline:MaxCapacity"] = "60";
        builder.Configuration["Logging:LiveLogPipeline:FlushInterval"] = "00:00:00.250";
        builder.Configuration["Logging:LiveLogPipeline:MaxBatchSize"] = "12";
        builder.Configuration["Logging:LiveLogPipeline:Mode"] = "Debounce";
        builder.Configuration["Logging:LiveLogPipeline:MinLogLevel"] = "Warning";
        _ = builder.Services.AddLogging(logging =>
        {
            _ = logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
            _ = logging.AddLiveLogPipeline();
        });

        var host = builder.Build();
        await host.StartAsync();

        var options = host.Services.GetRequiredService<IOptions<LiveLogPipelineOptions>>().Value;
        Assert.Equal(60, options.MaxCapacity);
        Assert.Equal(TimeSpan.FromMilliseconds(250), options.FlushInterval);
        Assert.Equal(12, options.MaxBatchSize);
        Assert.Equal(BatchMode.Debounce, options.Mode);
        Assert.Equal(LogLevel.Warning, options.MinLogLevel);

        await host.StopAsync();
        await DisposeHostAsync(host);
    }

    private static async Task DisposeHostAsync(IHost host)
    {
        if (host is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
            return;
        }

        host.Dispose();
    }

    private sealed class HostTestCategory;

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName)
        {
            return new CapturingLogger(Messages);
        }

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(System.Collections.Concurrent.ConcurrentBag<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return logLevel != LogLevel.None;
            }

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    messages.Add(formatter(state, exception));
                }
            }
        }
    }
}
