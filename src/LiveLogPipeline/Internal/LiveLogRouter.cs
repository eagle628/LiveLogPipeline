using System.Collections.Concurrent;
using System.Threading.Channels;

namespace LiveLogPipeline.Internal;

internal sealed class LiveLogRouter : IDisposable
{
    private readonly LiveLogPipelineCore _pipelineCore;
    private readonly ConcurrentDictionary<long, LiveLogPipelineCore> _scopedPipelines = new();

    private readonly Channel<LogEnvelope> _buffer;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _processingTask;

    public LiveLogRouter(LiveLogPipelineCore pipelineCore)
    {
        _pipelineCore = pipelineCore;
        
        _buffer = Channel.CreateBounded<LogEnvelope>(new BoundedChannelOptions(100)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        _processingTask = Task.Run(() => ProcessBufferAsync(_stop.Token));
    }
    public void Push(LogEnvelope entry)
    {
        _ = _buffer.Writer.TryWrite(entry);
    }
    public void Register(long scopeId, LiveLogPipelineCore pipeline)
    {
        if (!_scopedPipelines.TryAdd(scopeId, pipeline))
        {
            throw new InvalidOperationException($"Scope {scopeId} is already registered.");
        }
    }
    public void Unregister(long scopeId)
    {
        _ = _scopedPipelines.TryRemove(scopeId, out _);
    }
    private async Task ProcessBufferAsync(CancellationToken cancellationToken)
    {
        long sequenceId = 0;
        await foreach (var envelope in
            _buffer.Reader.ReadAllAsync(cancellationToken))
        {
            var logEntry = Convert(envelope, sequenceId);
            _pipelineCore.Push(logEntry);
            if (envelope.ScopeId is long scopeId
                && _scopedPipelines.TryGetValue(scopeId, out var scopedPipeline))
            {
                scopedPipeline.Push(logEntry);
            }
            sequenceId++;
        }
    }
    public void Dispose()
    {
        _ = _buffer.Writer.TryComplete();
        _stop.Cancel();

        try
        {
            _processingTask.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // 終了時にReaderを止めた場合は想定内
        }
        finally
        {
            _stop.Dispose();
        }
    }
    private LogEntry Convert(LogEnvelope envelope, long sequenceId)
    {
        return new LogEntry(
            sequenceId,
            envelope.Timestamp,
            envelope.LogLevel,
            envelope.EventId,
            envelope.Category,
            envelope.Message,
            envelope.Exception,
            envelope.ManagedThreadId);
    }
}
