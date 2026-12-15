using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LiveLogPipeline.Internal;

[ProviderAlias("LiveLogPipeline")]
internal class LiveLogPipelineLoggerProvider : ILoggerProvider
{
    private readonly LiveLogPipelineCore _core;
    private readonly IOptions<LiveLogPipelineOptions> _options;
    private readonly TimeProvider _timeProvider;

    public LiveLogPipelineLoggerProvider(
        LiveLogPipelineCore core,
        IOptions<LiveLogPipelineOptions> options,
        TimeProvider timeProvider)
    {
        _core = core;
        _options = options;
        _timeProvider = timeProvider;
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new LiveLogPipelineLogger(categoryName, _core, _options, _timeProvider);
    }

    public void Dispose()
    {
    }
}
