using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LiveLogPipeline.Internal;

internal class LiveLogPipelineLogger : ILogger
{
    private readonly string _categoryName;
    private readonly LiveLogPipelineCore _core;
    private readonly LiveLogPipelineOptions _options;
    private readonly TimeProvider _timeProvider;
    public LiveLogPipelineLogger(
        string categoryName,
        LiveLogPipelineCore core,
        IOptions<LiveLogPipelineOptions> options,
        TimeProvider timeProvider)
    {
        _categoryName = categoryName;
        _core = core;
        _options = options.Value;
        _timeProvider = timeProvider;
    }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        return null;
    }
    public bool IsEnabled(LogLevel logLevel)
    {
        // the log does not through from the LiveLogPipelineCore itself
        if (_categoryName == LiveLogPipelineCore.LOGGER_CATEGORY_NAME)
        {
            return false;
        }
        if (_core.IsDisposed)
        {
            return false;
        }
        return logLevel != LogLevel.None && logLevel >= _options.MinLogLevel;
    }
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        // early return if the log level is not enabled
        if (!IsEnabled(logLevel))
        {
            return;
        }
        // early return if options does not include event id
        // EventIds is empty, we should allow all event ids
        if (_options.IncludedEventIds is not null)
        {
            if (_options.IncludedEventIds.Count > 0 && !_options.IncludedEventIds.Contains(eventId.Id))
            {
                return;
            }
        }

        string message = formatter(state, exception);
        var entry = new LogEntry
        {
            SequenceId = 0,
            Category = _categoryName,
            LogLevel = logLevel,
            EventId = eventId,
            Message = message,
            Exception = exception,
            Timestamp = _timeProvider.GetUtcNow(),
            ManagedThreadId = Environment.CurrentManagedThreadId
        };
        _core.Enqueue(entry);
    }
}