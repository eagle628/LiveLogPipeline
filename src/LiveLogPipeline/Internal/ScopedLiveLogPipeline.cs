using Microsoft.Extensions.Options;

namespace LiveLogPipeline.Internal;

internal sealed class ScopedLiveLogPipeline : IScopedLiveLogPipeline, IDisposable
{
    private readonly LiveLogPipelineCore _pipeline;
    private readonly LiveLogRouter _router;
    private readonly LiveLogScopeContext.ScopeToken _scopeToken;

    public ScopedLiveLogPipeline(
        IOptions<LiveLogPipelineOptions> options,
        TimeProvider timeProvider,
        LiveLogRouter router,
        LiveLogScopeContext scopeContext)
    {
        _pipeline = new LiveLogPipelineCore(options, timeProvider);
        _router = router;
        _scopeToken = scopeContext.CreateScope();
        _router.Register(_scopeToken.ScopeId, _pipeline);
    }

    public int Count => _pipeline.Count;
    public int Capacity => _pipeline.Capacity;

    public event Action<LogBatchEventArgs>? LogBatchReceived
    {
        add => _pipeline.LogBatchReceived += value;
        remove => _pipeline.LogBatchReceived -= value;
    }

    public event LogBatchSpanAction? LogBatchReceivedFast
    {
        add => _pipeline.LogBatchReceivedFast += value;
        remove => _pipeline.LogBatchReceivedFast -= value;
    }

    public LogEntry[] GetSnapshot()
    {
        return _pipeline.GetSnapshot();
    }

    public int CopyTo(Span<LogEntry> destination)
    {
        return _pipeline.CopyTo(destination);
    }

    public void Dispose()
    {
        _scopeToken.Dispose();
        _router.Unregister(_scopeToken.ScopeId);
        _pipeline.Dispose();
    }
}
