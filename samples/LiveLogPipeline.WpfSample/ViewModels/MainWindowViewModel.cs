using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using LiveLogPipeline.WpfSample.Commands;
using LiveLogPipeline.WpfSample.Services;

namespace LiveLogPipeline.WpfSample.ViewModels;

public sealed class MainWindowViewModel : IDisposable, INotifyPropertyChanged
{
    private readonly ILiveLogPipeline _pipeline;
    private readonly DemoLogProducer _producer;
    private readonly Dispatcher _dispatcher;
    private bool _disposed;
    private bool _isBursting;
    private long _latestSequenceId;

    public MainWindowViewModel(
        ILiveLogPipeline pipeline,
        DemoLogProducer producer)
    {
        _pipeline = pipeline;
        _producer = producer;
        _dispatcher = Dispatcher.CurrentDispatcher;

        LogInformationCommand = new RelayCommand(_producer.LogInformation);
        LogErrorCommand = new RelayCommand(_producer.LogError);
        StartContinuousCommand = new RelayCommand(StartContinuousGeneration, () => !_producer.IsRunning);
        StopContinuousCommand = new RelayCommand(StopContinuousGeneration, () => _producer.IsRunning);
        GenerateBurstCommand = new AsyncRelayCommand(GenerateBurstAsync, () => !_isBursting);

        _pipeline.LogBatchReceived += OnLogBatchReceived;
        AppendEntries(_pipeline.GetSnapshot());
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get; } = "LiveLogPipeline WPF Sample";

    public ObservableCollection<LogEntry> Logs { get; } = [];

    public ICommand LogInformationCommand { get; }

    public ICommand LogErrorCommand { get; }

    public ICommand StartContinuousCommand { get; }

    public ICommand StopContinuousCommand { get; }

    public ICommand GenerateBurstCommand { get; }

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

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
