using System.Collections.Specialized;
using System.Windows.Threading;
using LiveLogPipeline.WpfSample.ViewModels;
using System.Windows;

namespace LiveLogPipeline.WpfSample;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private bool _scrollPending;

    public MainWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = _viewModel;
        _viewModel.Logs.CollectionChanged += OnLogsCollectionChanged;
        Closed += OnClosed;
    }

    private void OnLogsCollectionChanged(
        object? sender,
        NotifyCollectionChangedEventArgs e)
    {
        if (!_viewModel.AutoScroll || _scrollPending)
        {
            return;
        }

        _scrollPending = true;
        _ = Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            () =>
            {
                _scrollPending = false;

                if (_viewModel.AutoScroll && _viewModel.Logs.Count > 0)
                {
                    var lastVisibleItem = _viewModel.FilteredLogs
                        .Cast<object>()
                        .LastOrDefault();

                    if (lastVisibleItem is not null)
                    {
                        LogGrid.ScrollIntoView(lastVisibleItem);
                    }
                }
            });
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _viewModel.Logs.CollectionChanged -= OnLogsCollectionChanged;
        Closed -= OnClosed;
    }
}
