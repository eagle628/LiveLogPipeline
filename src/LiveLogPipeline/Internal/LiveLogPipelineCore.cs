using LiveLogPipeline;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Threading.Channels;

namespace LiveLogPipeline.Internal;

internal sealed class LiveLogPipelineCore : ILiveLogPipeline, IAsyncDisposable
{
    private readonly ILogger<LiveLogPipelineCore> _logger;
    private readonly Channel<LogEntry> _logQueue;
    private readonly Task _processingTask;
    private readonly CancellationTokenSource _cts;

    private readonly Lock _ringBufferLock;
    private readonly LogEntry[] _logRingBuffer;
    private int _ringBufferTopIndex;
    private int _count;

    private bool _disposed;
    public LiveLogPipelineCore(ILogger<LiveLogPipelineCore> logger, IOptions<LiveLogPipelineOptions> options)
    {
        _logger = logger;
        var opts = options.Value;

        //TODO: validate options when DI registers
        int capacity = opts.MaxCapacity < 1 ? 200 : opts.MaxCapacity;
        Capacity = capacity;

        // Prepare channel
        //TODO: check overflow
        int queueCapacity = Capacity*2;
        _logQueue = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        // Prepare ring buffer
        _ringBufferLock = new Lock();
        _logRingBuffer = new LogEntry[capacity];
        _ringBufferTopIndex = 0;

        _cts = new CancellationTokenSource();
        _processingTask = Task.Run(() => ProcessLogQueueAsync(_cts.Token));
        _disposed = false;
    }

    private async Task ProcessLogQueueAsync(CancellationToken cancellationToken = default)
    {
        long sequenceId = 0;
        await foreach (var logEntry in _logQueue.Reader.ReadAllAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stampedLogEntry = logEntry with { SequenceId = sequenceId };
            lock (_ringBufferLock)
            {
                _logRingBuffer[_ringBufferTopIndex] = stampedLogEntry;
                _ringBufferTopIndex = (_ringBufferTopIndex + 1) % Capacity;
                _count = Math.Min(_count + 1, Capacity);
            }
            sequenceId++;
        }
    }

    public void Enqueue(LogEntry logEntry)
    {
        _ = _logQueue.Writer.TryWrite(logEntry);
    }
    public int Capacity { get; }

    public int Count
    {
        get
        {
            // OPT: _count no longer needs to be updated once the buffer is full, so we might be able to remove the lock.
            lock (_ringBufferLock)
            {
                return _count;
            }
        }
    }
    public LogEntry[] GetSnapshot()
    {
        lock (_ringBufferLock)
        {
            var snapshot = new LogEntry[_count];
            _ = CopyToCore(snapshot);
            return snapshot;
        }
    }
    public int CopyTo(Span<LogEntry> destination)
    {
        lock (_ringBufferLock)
        {
            if (destination.Length < _count)
            {
                throw new ArgumentException("Destination span is too small.", nameof(destination));
            }
            return CopyToCore(destination);
        }
    }
    private int CopyToCore(Span<LogEntry> destination)
    {
        if (_count == 0)
        {
            return 0;
        }
        if (_count < Capacity)
        {
            _logRingBuffer.AsSpan(0, _count).CopyTo(destination);
            return _count;
        }
        _logRingBuffer.AsSpan(_ringBufferTopIndex).CopyTo(destination);
        _logRingBuffer.AsSpan(0, _ringBufferTopIndex).CopyTo(destination[(Capacity - _ringBufferTopIndex)..]);
        return _count;
    }
    public event Action<LogBatchEventArgs>? LogBatchReceived;
    public event LogBatchSpanAction? LogBatchReceivedFast;
    public async ValueTask DisposeAsync()
{
    // not considering concurrent call, because this class is managed by genric host
    if (_disposed)
    {
        return;
    }
    _disposed = true;

    _ = _logQueue.Writer.TryComplete();
    //TODO: consider handling exceptions from CancelAsync()
    await _cts.CancelAsync().ConfigureAwait(false);

    try
    {
        await _processingTask.ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
    {
        // ignore cancel operation
    }
    catch (Exception ex)
    {
        _logger.LogError(ex, "While stopping the log processing task, an error occurred.");
    }
    finally
    {
        _cts.Dispose();
    }
}
}