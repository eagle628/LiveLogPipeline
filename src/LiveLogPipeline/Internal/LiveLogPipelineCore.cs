using LiveLogPipeline;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Buffers;
using System.Threading.Channels;

namespace LiveLogPipeline.Internal;

internal sealed class LiveLogPipelineCore : ILiveLogPipeline, IAsyncDisposable
{
    internal static readonly string LOGGER_CATEGORY_NAME = typeof(LiveLogPipelineCore).FullName!;
    private readonly LiveLogPipelineCoreLoggerFactory _loggerFactory;
    private readonly Channel<LogEntry> _logQueue;
    private readonly Task _processingTask;
    private readonly CancellationTokenSource _cts;

    private readonly Lock _ringBufferLock;
    private readonly LogEntry[] _logRingBuffer;
    private int _ringBufferTopIndex;
    private int _count;

    private readonly TimeSpan _flushInterval;
    private readonly int _maxBatchSize;
    private readonly BatchMode _batchMode;

    private readonly LogEntry[] _pendingLogEntries;
    private int _pendingLogEntriesCount;
    private bool _isTimerRunning;
    private readonly ITimer _flushTimer;

    private volatile bool _disposed;
    internal bool IsDisposed => _disposed;
    public LiveLogPipelineCore(LiveLogPipelineCoreLoggerFactory loggerFactory, IOptions<LiveLogPipelineOptions> options, TimeProvider timeProvider)
    {
        _loggerFactory = loggerFactory;
        var opts = options.Value;

        // assume options have been validated by DI
        Capacity = opts.MaxCapacity;;
        _flushInterval = opts.FlushInterval;
        _maxBatchSize = opts.MaxBatchSize;
        _batchMode = opts.Mode;

        _pendingLogEntries = new LogEntry[_maxBatchSize];
        _pendingLogEntriesCount = 0;
        _isTimerRunning = false;
        _flushTimer = timeProvider.CreateTimer(FlushCallback, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        // Prepare channel
        int queueCapacity = Capacity*2;
        _logQueue = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        // Prepare ring buffer
        _ringBufferLock = new Lock();
        _logRingBuffer = new LogEntry[Capacity];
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
                // event impl
                if (!_isTimerRunning || _batchMode == BatchMode.Debounce)
                {
                    _ = _flushTimer.Change(_flushInterval, Timeout.InfiniteTimeSpan);
                    _isTimerRunning = true;
                }
                _pendingLogEntries[_pendingLogEntriesCount] = stampedLogEntry;
                _pendingLogEntriesCount++;
                if (_pendingLogEntriesCount == _maxBatchSize)
                {
                    FlushLocked();
                }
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

    private void FlushCallback(object? state)
    {
        lock (_ringBufferLock)
        {
            if (_disposed)
            {
                return;
            }
            FlushLocked();
        }
    }
    private void FlushLocked()
    {
        if (_isTimerRunning)
        {
            _ = _flushTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _isTimerRunning = false;
        }

        int batchCount = _pendingLogEntriesCount;
        if (batchCount == 0)
        {
            return;
        }

        Action<LogBatchEventArgs>? safeHandler = LogBatchReceived;
        LogBatchSpanAction? fastHandler = LogBatchReceivedFast;

        LogEntry[]? safeBatch = safeHandler is null
            ? null
            : _pendingLogEntries.AsSpan(0, batchCount).ToArray();
        LogEntry[]? fastBatch = null;

        if (fastHandler is not null)
        {
            fastBatch = ArrayPool<LogEntry>.Shared.Rent(batchCount);
            _pendingLogEntries.AsSpan(0, batchCount).CopyTo(fastBatch);
        }

        Array.Clear(_pendingLogEntries, 0, batchCount);
        _pendingLogEntriesCount = 0;

        if (safeBatch is not null)
        {
            InvokeSafeHandlers(safeHandler!, safeBatch);
        }
        if (fastBatch is not null)
        {
            try
            {
                InvokeFastHandlers(fastHandler, fastBatch.AsSpan(0, batchCount));
            }
            finally
            {
                ArrayPool<LogEntry>.Shared.Return(fastBatch, clearArray: true);
            }
        }
    }
    private void InvokeSafeHandlers(Action<LogBatchEventArgs> handler, LogEntry[] batch)
    {
        var args = new LogBatchEventArgs(batch);

        if (handler is null)
        {
            return;
        }

        // .NET 9++ optimization
        if (handler.HasSingleTarget)
        {
            try
            {
                handler(args);
            }
            catch (Exception ex)
            {
                try
                {
                    Logger.LogError(ex, "An error occurred while invoking the single target of LogBatchReceived.");
                }
                catch
                {
                    // ignore any exceptions thrown while logging the error
                }
            }
            return;
        }

        foreach (Delegate subscriber in handler.GetInvocationList())
        {
            try
            {
                ((Action<LogBatchEventArgs>)subscriber).Invoke(args);
            }
            catch (Exception ex)
            {
                try
                {
                    Logger.LogError(ex, "An error occurred while invoking a subscriber of LogBatchReceived.");
                }
                catch
                {
                    // ignore any exceptions thrown while logging the error
                }
            }
        }
    }
    private void InvokeFastHandlers(LogBatchSpanAction? handler, ReadOnlySpan<LogEntry> batch)
    {
        if (handler is null)
        {
            return;
        }

        handler(batch);
    }
    public async ValueTask DisposeAsync()
    {
        // not considering concurrent call, because this class is managed by genric host
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _ = _logQueue.Writer.TryComplete();
        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                Logger.LogError(ex, "While stopping the log processing task, an error occurred.");
            }
            catch
            {
                // ignore any exceptions thrown while disposing the log processing task
            }
        }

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
            try
            {
                Logger.LogError(ex, "While stopping the log processing task, an error occurred.");
            }
            catch
            {
                // ignore any exceptions thrown while disposing the log processing task
            }
        }
        finally
        {
            _cts.Dispose();
        }
        if (_isTimerRunning)
        {
            _ = _flushTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _isTimerRunning = false;
        }
        await _flushTimer.DisposeAsync();
        Array.Clear(_pendingLogEntries);
        LogBatchReceived = null;
        LogBatchReceivedFast = null;
    }
    private ILogger Logger => _loggerFactory.CreateLogger(LOGGER_CATEGORY_NAME);
}