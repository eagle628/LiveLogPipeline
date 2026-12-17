using LiveLogPipeline.WpfSample.ViewModels;
using System.Windows;

namespace LiveLogPipeline.WpfSample;

public partial class MainWindow : Window
{
    public MainWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
