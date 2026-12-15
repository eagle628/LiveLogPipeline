using Microsoft.Extensions.Logging;

namespace LiveLogPipeline.Internal;

internal class LiveLogPipelineCoreLoggerFactory
{
    private readonly Func<ILoggerFactory> _getFactory;

    public LiveLogPipelineCoreLoggerFactory(Func<ILoggerFactory> getFactory)
    {
        _getFactory = getFactory;
    }

    public ILogger CreateLogger(string categoryName)
        => _getFactory().CreateLogger(categoryName);
}