using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using LiveLogPipeline.WpfSample.Services;
using LiveLogPipeline.WpfSample.ViewModels;
using System.Windows;

namespace LiveLogPipeline.WpfSample;

public partial class App : Application
{
    private IHost? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var builder = Host.CreateApplicationBuilder(e.Args);
        _ = builder.Services.AddLogging(logging => logging.AddLiveLogPipeline());
        _ = builder.Services.AddSingleton<DemoLogProducer>();
        _ = builder.Services.AddHostedService(provider => provider.GetRequiredService<DemoLogProducer>());
        _ = builder.Services.AddSingleton<MainWindowViewModel>();
        _ = builder.Services.AddSingleton<MainWindow>();

        _host = builder.Build();
        _host.StartAsync().GetAwaiter().GetResult();

        MainWindow = _host.Services.GetRequiredService<MainWindow>();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            _host.StopAsync().GetAwaiter().GetResult();
            _host.Dispose();
        }

        base.OnExit(e);
    }
}
