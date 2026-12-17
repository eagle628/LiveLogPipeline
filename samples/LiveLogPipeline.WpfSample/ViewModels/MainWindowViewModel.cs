using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using LiveLogPipeline.WpfSample.Commands;
using LiveLogPipeline.WpfSample.Services;

namespace LiveLogPipeline.WpfSample.ViewModels;

public sealed class MainWindowViewModel : IDisposable, INotifyPropertyChanged
{
    private const int MaxDisplayedLogCount = 2_000;
    private readonly ILiveLogPipeline _pipeline;
    private readonly DemoLogProducer _producer;
    private readonly Dispatcher _dispatcher;
    private bool _autoScroll = true;
    private bool _disposed;
    private bool _isBursting;
    private string _selectedLogLevelFilter = "All";
    private long _latestSequenceId;

    public MainWindowViewModel(
        ILiveLogPipeline pipeline,
        DemoLogProducer producer)
    {
        _pipeline = pipeline;
        _producer = producer;
        _dispatcher = Dispatcher.CurrentDispatcher;
        FilteredLogs = new CollectionViewSource { Source = Logs }.View;
        FilteredLogs.Filter = FilterLog;

        LogInformationCommand = new RelayCommand(_producer.LogInformation);
        LogErrorCommand = new RelayCommand(_producer.LogError);
        StartContinuousCommand = new RelayCommand(StartContinuousGeneration, () => !_producer.IsRunning);
        StopContinuousCommand = new RelayCommand(StopContinuousGeneration, () => _producer.IsRunning);
        GenerateBurstCommand = new AsyncRelayCommand(GenerateBurstAsync, () => !_isBursting);
        ClearCommand = new RelayCommand(ClearLogs, () => Logs.Count > 0);
        ReloadSnapshotCommand = new RelayCommand(ReloadSnapshot);
        CopyCommand = new RelayCommand(CopyVisibleLogs, () => FilteredLogs.Cast<LogEntry>().Any());

        Logs.CollectionChanged += OnLogsCollectionChanged;
        _pipeline.LogBatchReceived += OnLogBatchReceived;
        AppendEntries(_pipeline.GetSnapshot());
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get; } = "LiveLogPipeline WPF Sample";

    public ObservableCollection<LogEntry> Logs { get; } = [];

    public ICollectionView FilteredLogs { get; }

    public IReadOnlyList<string> LogLevelFilters { get; } =
    [
        "All",
        nameof(Microsoft.Extensions.Logging.LogLevel.Trace),
        nameof(Microsoft.Extensions.Logging.LogLevel.Debug),
        nameof(Microsoft.Extensions.Logging.LogLevel.Information),
        nameof(Microsoft.Extensions.Logging.LogLevel.Warning),
        nameof(Microsoft.Extensions.Logging.LogLevel.Error),
        nameof(Microsoft.Extensions.Logging.LogLevel.Critical)
    ];

    public string SelectedLogLevelFilter
    {
        get => _selectedLogLevelFilter;
        set
        {
            if (_selectedLogLevelFilter == value)
            {
                return;
            }

            _selectedLogLevelFilter = value;
            FilteredLogs.Refresh();
            OnPropertyChanged();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool AutoScroll
    {
        get => _autoScroll;
        set
        {
            if (_autoScroll == value)
            {
                return;
            }

            _autoScroll = value;
            OnPropertyChanged();
        }
    }

    public int DisplayLimit => MaxDisplayedLogCount;

    public ICommand LogInformationCommand { get; }

    public ICommand LogErrorCommand { get; }

    public ICommand StartContinuousCommand { get; }

    public ICommand StopContinuousCommand { get; }

    public ICommand GenerateBurstCommand { get; }

    public ICommand ClearCommand { get; }

    public ICommand ReloadSnapshotCommand { get; }

    public ICommand CopyCommand { get; }

    public bool IsContinuousGenerationRunning => _producer.IsRunning;

    public bool IsBursting
    {
        get => _isBursting;
        private set
        {
            if (_isBursting == value)
            {
                return;
            }

            _isBursting = value;
            OnPropertyChanged();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Logs.CollectionChanged -= OnLogsCollectionChanged;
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

        TrimDisplayedLogs();
    }

    private void StartContinuousGeneration()
    {
        _producer.StartContinuousGeneration();
        OnPropertyChanged(nameof(IsContinuousGenerationRunning));
        CommandManager.InvalidateRequerySuggested();
    }

    private void StopContinuousGeneration()
    {
        _producer.StopContinuousGeneration();
        OnPropertyChanged(nameof(IsContinuousGenerationRunning));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task GenerateBurstAsync()
    {
        IsBursting = true;
        CommandManager.InvalidateRequerySuggested();

        try
        {
            await _producer.GenerateBurstAsync();
        }
        finally
        {
            IsBursting = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void ClearLogs()
    {
        Logs.Clear();
    }

    private void ReloadSnapshot()
    {
        Logs.Clear();
        _latestSequenceId = 0;
        AppendEntries(_pipeline.GetSnapshot());
    }

    private void CopyVisibleLogs()
    {
        var text = new StringBuilder();

        foreach (var entry in FilteredLogs.Cast<LogEntry>())
        {
            _ = text.Append('[')
                .Append(entry.Timestamp.ToString("O"))
                .Append("] [")
                .Append(entry.LogLevel)
                .Append("] [")
                .Append(entry.Category)
                .Append("] ")
                .Append(entry.Message);

            if (entry.Exception is not null)
            {
                _ = text.AppendLine()
                    .Append(entry.Exception);
            }

            _ = text.AppendLine();
        }

        Clipboard.SetText(text.ToString());
    }

    private bool FilterLog(object item)
    {
        if (_selectedLogLevelFilter == "All")
        {
            return true;
        }

        return item is LogEntry entry
            && entry.LogLevel.ToString() == _selectedLogLevelFilter;
    }

    private void TrimDisplayedLogs()
    {
        var excessCount = Logs.Count - MaxDisplayedLogCount;
        for (var index = 0; index < excessCount; index++)
        {
            Logs.RemoveAt(0);
        }
    }

    private void OnLogsCollectionChanged(
        object? sender,
        NotifyCollectionChangedEventArgs e)
    {
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
