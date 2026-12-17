using System.Collections.ObjectModel;
using System.Windows.Threading;

namespace LiveLogPipeline.WpfSample.ViewModels;

public sealed class MainWindowViewModel : IDisposable
{
    private readonly ILiveLogPipeline _pipeline;
    private readonly Dispatcher _dispatcher;
    private bool _disposed;
    private long _latestSequenceId;

    public MainWindowViewModel(ILiveLogPipeline pipeline)
    {
        _pipeline = pipeline;
        _dispatcher = Dispatcher.CurrentDispatcher;

        _pipeline.LogBatchReceived += OnLogBatchReceived;
        AppendEntries(_pipeline.GetSnapshot());
    }

    public string Title { get; } = "LiveLogPipeline WPF Sample";

    public ObservableCollection<LogEntry> Logs { get; } = [];

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pipeline.LogBatchReceived -= OnLogBatchReceived;
    }

    private void OnLogBatchReceived(LogBatchEventArgs args)
    {
        var entries = args.Entries;
        _ = _dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            () => AppendEntries(entries));
    }

    private void AppendEntries(ReadOnlyMemory<LogEntry> entries)
    {
        AppendEntries(entries.Span);
    }

    private void AppendEntries(ReadOnlySpan<LogEntry> entries)
    {
        if (_disposed)
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (entry.SequenceId <= _latestSequenceId)
            {
                continue;
            }

            Logs.Add(entry);
            _latestSequenceId = entry.SequenceId;
        }
    }
}
