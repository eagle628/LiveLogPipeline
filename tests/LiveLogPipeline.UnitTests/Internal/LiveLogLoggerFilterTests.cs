using LiveLogPipeline.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LiveLogPipeline.UnitTests.Internal;

public sealed class LiveLogLoggerFilterTests
{
    [Theory]
    [InlineData(LogLevel.Information, LogLevel.Trace, false)]
    [InlineData(LogLevel.Information, LogLevel.Debug, false)]
    [InlineData(LogLevel.Information, LogLevel.Information, true)]
    [InlineData(LogLevel.Information, LogLevel.Warning, true)]
    [InlineData(LogLevel.Information, LogLevel.Critical, true)]
    [InlineData(LogLevel.Information, LogLevel.None, false)]
    [InlineData(LogLevel.Trace, LogLevel.Trace, true)]
    [InlineData(LogLevel.None, LogLevel.Critical, false)]
    [InlineData(LogLevel.None, LogLevel.None, false)]
    public void IsEnabled_RespectsMinimumLevelAndNone(
        LogLevel minimumLevel,
        LogLevel level,
        bool expected)
    {
        using var fixture = new LoggerFixture(new LiveLogPipelineOptions
        {
            MinLogLevel = minimumLevel,
        });

        Assert.Equal(expected, fixture.Logger.IsEnabled(level));
    }

    [Theory]
    [InlineData(LogLevel.Information, LogLevel.Debug, false)]
    [InlineData(LogLevel.Information, LogLevel.Information, true)]
    [InlineData(LogLevel.Information, LogLevel.Warning, true)]
    [InlineData(LogLevel.Trace, LogLevel.None, false)]
    [InlineData(LogLevel.None, LogLevel.Critical, false)]
    public async Task Log_RespectsMinimumLevelAndNone(
        LogLevel minimumLevel,
        LogLevel level,
        bool expected)
    {
        using var fixture = new LoggerFixture(new LiveLogPipelineOptions
        {
            MinLogLevel = minimumLevel,
        });
        int formatterCalls = 0;

        fixture.Logger.Log(level, new EventId(42), "message", null, (state, _) =>
        {
            formatterCalls++;
            return state;
        });
        LogEntry[] entries = await fixture.GetEntriesAsync();

        Assert.Equal(expected ? 1 : 0, formatterCalls);
        if (expected)
        {
            LogEntry entry = Assert.Single(entries);
            Assert.Equal(level, entry.LogLevel);
            Assert.Equal(42, entry.EventId.Id);
            Assert.Equal("message", entry.Message);
        }
        else
        {
            Assert.Empty(entries);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Log_WhenEventIdsAreNullOrEmpty_AllowsAllEventIds(bool empty)
    {
        using var fixture = new LoggerFixture(new LiveLogPipelineOptions
        {
            IncludedEventIds = empty ? [] : null,
        });

        fixture.Logger.Log(LogLevel.Information, new EventId(1), "first", null, Format);
        fixture.Logger.Log(LogLevel.Information, new EventId(2), "second", null, Format);
        LogEntry[] entries = await fixture.GetEntriesAsync();

        Assert.Equal([1, 2], entries.Select(entry => entry.EventId.Id));
        Assert.Equal(["first", "second"], entries.Select(entry => entry.Message));
    }

    [Fact]
    public async Task Log_WhenEventIdsAreSpecified_OnlyAllowsMatchingIds()
    {
        using var fixture = new LoggerFixture(new LiveLogPipelineOptions
        {
            IncludedEventIds = [10],
        });
        int formatterCalls = 0;
        string FormatAndCount(string state, Exception? _)
        {
            formatterCalls++;
            return state;
        }

        fixture.Logger.Log(LogLevel.Information, new EventId(10, "First"), "first", null, FormatAndCount);
        fixture.Logger.Log(LogLevel.Information, new EventId(11), "excluded", null, FormatAndCount);
        fixture.Logger.Log(LogLevel.Information, new EventId(10, "Second"), "second", null, FormatAndCount);
        LogEntry[] entries = await fixture.GetEntriesAsync();

        Assert.Equal(2, formatterCalls);
        Assert.Equal(["first", "second"], entries.Select(entry => entry.Message));
        Assert.Equal(["First", "Second"], entries.Select(entry => entry.EventId.Name));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task Log_WhenFormattedMessageIsNullOrEmpty_DoesNotDeliverEntry(string? message)
    {
        using var fixture = new LoggerFixture(new LiveLogPipelineOptions());
        int formatterCalls = 0;

        fixture.Logger.Log(LogLevel.Information, new EventId(1), "state", null, (_, _) =>
        {
            formatterCalls++;
            return message!;
        });
        LogEntry[] entries = await fixture.GetEntriesAsync();

        Assert.Equal(1, formatterCalls);
        Assert.Empty(entries);
    }

    private static string Format(string state, Exception? exception) => state;

    private sealed class LoggerFixture : IDisposable
    {
        private readonly LiveLogPipelineCore _pipeline;
        private readonly LiveLogRouter _router;

        public LoggerFixture(LiveLogPipelineOptions options)
        {
            _pipeline = new LiveLogPipelineCore(
                Options.Create(new LiveLogPipelineOptions
                {
                    MinimumRetainedEntryCount = 16,
                    MaxBatchSize = 1,
                    FlushInterval = Timeout.InfiniteTimeSpan,
                }),
                TimeProvider.System);
            _router = new LiveLogRouter(_pipeline);
            Logger = new LiveLogLogger(
                "TestCategory",
                _router,
                options,
                new LiveLogScopeContext(),
                TimeProvider.System);
        }

        public LiveLogLogger Logger { get; }

        public async Task<LogEntry[]> GetEntriesAsync()
        {
            const string MARKER_CATEGORY = "LoggerFilterTestMarker";
            var processed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _pipeline.LogBatchReceived += args =>
            {
                if (args.Entries.Span[0].Category == MARKER_CATEGORY)
                {
                    _ = processed.TrySetResult();
                }
            };
            _router.Push(new LogEnvelope(
                DateTimeOffset.UnixEpoch,
                LogLevel.Information,
                new EventId(0),
                MARKER_CATEGORY,
                "marker",
                null));

            await processed.Task.WaitAsync(TimeSpan.FromSeconds(10));

            LogEntry[] snapshot = _pipeline.GetSnapshot();
            Assert.Equal(MARKER_CATEGORY, snapshot[^1].Category);
            return snapshot[..^1];
        }

        public void Dispose()
        {
            _router.Dispose();
            _pipeline.Dispose();
        }
    }
}
