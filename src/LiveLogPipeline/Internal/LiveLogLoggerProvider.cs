using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using LiveLogPipeline;
namespace LiveLogPipeline.Internal;

[ProviderAlias("LiveLog")]
internal sealed class LiveLogLoggerProvider : ILoggerProvider
{
    private readonly LiveLogRouter _router;
    private readonly LiveLogPipelineOptions _options;
    private readonly LiveLogScopeContext _scopeContext;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, ILogger> _loggers;
    public LiveLogLoggerProvider(
        LiveLogRouter router,
        IOptions<LiveLogPipelineOptions> options,
        LiveLogScopeContext scopeContext,
        TimeProvider timeProvider)
    {
        _router = router;
        _options = options.Value;
        _scopeContext = scopeContext;
        _timeProvider = timeProvider;
        _loggers = new ConcurrentDictionary<string, ILogger>();
    }
    public ILogger CreateLogger(string categoryName)
    {
        return _loggers.GetOrAdd(
            categoryName,
            name => new LiveLogLogger(name, _router, _options, _scopeContext, _timeProvider));
    }

    public void Dispose()
    {
    }
}