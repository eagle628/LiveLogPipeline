using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace LiveLogPipeline.Tests;

public sealed class LoggingPipelineTests
{
    [Fact]
    public void AddLiveLogPipeline_RegistersDefaults()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline());

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<LiveLogPipelineOptions>>().Value;

        Assert.Equal(200, options.MaxCapacity);
        Assert.Equal(TimeSpan.FromMilliseconds(100), options.FlushInterval);
        Assert.Equal(100, options.MaxBatchSize);
        Assert.Equal(BatchMode.Periodic, options.Mode);
        Assert.Equal(LogLevel.Information, options.MinLogLevel);
        Assert.Null(options.IncludedEventIds);
    }

    [Fact]
    public void AddLiveLogPipeline_AppliesActionConfiguration()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline(options =>
        {
            options.MaxCapacity = 500;
            options.FlushInterval = TimeSpan.FromMilliseconds(250);
            options.MaxBatchSize = 25;
            options.Mode = BatchMode.Debounce;
            options.MinLogLevel = LogLevel.Warning;
            options.IncludedEventIds = [42];
        }));

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<LiveLogPipelineOptions>>().Value;

        Assert.Equal(500, options.MaxCapacity);
        Assert.Equal(TimeSpan.FromMilliseconds(250), options.FlushInterval);
        Assert.Equal(25, options.MaxBatchSize);
        Assert.Equal(BatchMode.Debounce, options.Mode);
        Assert.Equal(LogLevel.Warning, options.MinLogLevel);
        Assert.Equal([42], options.IncludedEventIds);
    }

    [Fact]
    public void AddLiveLogPipeline_ReadsLoggingLiveLogPipelineSection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LiveLogPipeline:MaxCapacity"] = "80",
                ["Logging:LiveLogPipeline:FlushInterval"] = "00:00:00.500",
                ["Logging:LiveLogPipeline:MaxBatchSize"] = "10",
                ["Logging:LiveLogPipeline:Mode"] = "Debounce",
                ["Logging:LiveLogPipeline:MinLogLevel"] = "Error"
            })
            .Build();

        var services = new ServiceCollection();
        _ = services.AddSingleton<IConfiguration>(configuration);
        _ = services.AddLogging(builder =>
        {
            _ = builder.AddConfiguration(configuration.GetSection("Logging"));
            _ = builder.AddLiveLogPipeline();
        });

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<LiveLogPipelineOptions>>().Value;

        Assert.Equal(80, options.MaxCapacity);
        Assert.Equal(TimeSpan.FromMilliseconds(500), options.FlushInterval);
        Assert.Equal(10, options.MaxBatchSize);
        Assert.Equal(BatchMode.Debounce, options.Mode);
        Assert.Equal(LogLevel.Error, options.MinLogLevel);
    }

    [Theory]
    [InlineData("MaxCapacity", "0")]
    [InlineData("MaxCapacity", "1073741824")]
    [InlineData("FlushInterval", "00:00:00")]
    [InlineData("MaxBatchSize", "0")]
    [InlineData("Mode", "99")]
    [InlineData("MinLogLevel", "99")]
    public void AddLiveLogPipeline_RejectsInvalidConfiguredOptions(string key, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"Logging:LiveLogPipeline:{key}"] = value
            })
            .Build();

        var services = new ServiceCollection();
        _ = services.AddSingleton<IConfiguration>(configuration);
        _ = services.AddLogging(builder =>
        {
            _ = builder.AddConfiguration(configuration.GetSection("Logging"));
            _ = builder.AddLiveLogPipeline();
        });

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<LiveLogPipelineOptions>>();

        var exception = Assert.Throws<OptionsValidationException>(() => options.Value);
        Assert.Contains(exception.Failures, failure => failure.Contains(key, StringComparison.Ordinal));
    }

    [Fact(Timeout = 5000)]
    public async Task AddLiveLogPipeline_ReturnsSingletonPipeline()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline());

        await using var provider = services.BuildServiceProvider();
        var first = provider.GetRequiredService<ILiveLogPipeline>();
        var second = provider.GetRequiredService<ILiveLogPipeline>();

        Assert.Same(first, second);
        Assert.Equal(first.Capacity, second.Capacity);
    }

    [Fact(Timeout = 5000)]
    public async Task RealLogger_MinLogLevelFiltersBeforeFormatting()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline(options =>
        {
            options.MinLogLevel = LogLevel.Warning;
            options.MaxBatchSize = 1;
        }));

        await using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<TestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();
        var filteredFormatter = new Mock<Func<string, Exception?, string>>(MockBehavior.Strict);
        var acceptedFormatter = new Mock<Func<string, Exception?, string>>(MockBehavior.Strict);
        _ = filteredFormatter.Setup(formatter => formatter("information", null)).Returns("information");
        _ = acceptedFormatter.Setup(formatter => formatter("warning", null)).Returns("warning");
        var batchTask = TestWait.WaitForBatchAsync(pipeline);

        logger.Log(
            LogLevel.Information,
            new EventId(1),
            "information",
            exception: null,
            formatter: filteredFormatter.Object);

        Assert.False(logger.IsEnabled(LogLevel.Information));
        Assert.Equal(0, pipeline.Count);

        logger.Log(
            LogLevel.Warning,
            new EventId(2),
            "warning",
            exception: null,
            formatter: acceptedFormatter.Object);

        Assert.True(logger.IsEnabled(LogLevel.Warning));
        var batch = await batchTask;
        Assert.Equal(1, batch.Entries.Length);
        Assert.Equal("warning", pipeline.GetSnapshot()[0].Message);
        filteredFormatter.Verify(formatter => formatter("information", null), Times.Never);
        acceptedFormatter.Verify(formatter => formatter("warning", null), Times.Once);
    }

    [Fact(Timeout = 5000)]
    public async Task RealLogger_IncludedEventIdsFilterBeforeFormatting()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline(options =>
        {
            options.MinLogLevel = LogLevel.Information;
            options.IncludedEventIds = [42];
            options.MaxBatchSize = 1;
        }));

        await using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<TestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();
        var filteredFormatter = new Mock<Func<string, Exception?, string>>(MockBehavior.Strict);
        var acceptedFormatter = new Mock<Func<string, Exception?, string>>(MockBehavior.Strict);
        _ = filteredFormatter.Setup(formatter => formatter("filtered", null)).Returns("filtered");
        _ = acceptedFormatter.Setup(formatter => formatter("accepted", null)).Returns("accepted");
        var batchTask = TestWait.WaitForBatchAsync(pipeline);

        logger.Log(
            LogLevel.Information,
            new EventId(41),
            "filtered",
            exception: null,
            formatter: filteredFormatter.Object);

        logger.Log(
            LogLevel.Information,
            new EventId(42),
            "accepted",
            exception: null,
            formatter: acceptedFormatter.Object);

        _ =await batchTask;
        var entry = Assert.Single(pipeline.GetSnapshot());
        Assert.Equal(42, entry.EventId.Id);
        Assert.Equal("accepted", entry.Message);
        filteredFormatter.Verify(formatter => formatter("filtered", null), Times.Never);
        acceptedFormatter.Verify(formatter => formatter("accepted", null), Times.Once);
    }

    [Theory(Timeout = 5000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RealLogger_NullOrEmptyIncludedEventIdsAllowAll(bool useEmptySet)
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline(options =>
        {
            options.IncludedEventIds = useEmptySet ? [] : null;
            options.MaxBatchSize = 2;
        }));

        await using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<TestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();
        var batchTask = TestWait.WaitForBatchAsync(pipeline);

        logger.LogInformation(new EventId(1), "one");
        logger.LogInformation(new EventId(99), "two");

        var batch = await batchTask;
        Assert.Equal(2, batch.Entries.Length);
        Assert.Equal(2, pipeline.GetSnapshot().Length);
    }

    [Fact(Timeout = 5000)]
    public async Task RealLogger_StoresEntryMetadata()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline(options =>
        {
            options.MaxBatchSize = 1;
        }));

        await using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<TestCategory>>();
        var pipeline = provider.GetRequiredService<ILiveLogPipeline>();
        var exception = new InvalidOperationException("failure");
        var managedThreadId = Environment.CurrentManagedThreadId;
        var batchTask = TestWait.WaitForBatchAsync(pipeline);

        logger.Log(
            LogLevel.Error,
            new EventId(123, "TestEvent"),
            "message",
            exception,
            static (_, _) => "formatted message");

        _ =await batchTask;
        var entry = Assert.Single(pipeline.GetSnapshot());

        Assert.Equal(LogLevel.Error, entry.LogLevel);
        Assert.Equal(123, entry.EventId.Id);
        Assert.Equal("TestEvent", entry.EventId.Name);
        Assert.Equal("formatted message", entry.Message);
        Assert.Same(exception, entry.Exception);
        Assert.Equal(typeof(TestCategory).FullName!.Replace('+', '.'), entry.Category);
        Assert.Equal(managedThreadId, entry.ManagedThreadId);
        Assert.NotEqual(default, entry.Timestamp);
        Assert.True(entry.Timestamp <= DateTimeOffset.UtcNow);
    }

    [Fact(Timeout = 5000)]
    public async Task RealLogger_LogLevelNoneIsNeverEnabled()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder => builder.AddLiveLogPipeline());

        await using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<TestCategory>>();

        Assert.False(logger.IsEnabled(LogLevel.None));
    }

    private sealed class TestCategory {}
}
