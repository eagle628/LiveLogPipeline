using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LiveLogPipeline.WpfSample.Services;

public sealed class DemoLogProducer(ILogger<DemoLogProducer> logger) : BackgroundService
{
    private readonly SemaphoreSlim _startSignal = new(0, 1);
    private volatile bool _isRunning;
    private int _sequence;

    public bool IsRunning => _isRunning;

    public void LogInformation()
    {
        logger.LogInformation(
            new EventId(1001, nameof(LogInformation)),
            "Manual information log {Sequence}",
            Interlocked.Increment(ref _sequence));
    }

    public void LogError()
    {
        var exception = new InvalidOperationException("Simulated failure for the WPF sample.");
        logger.LogError(
            new EventId(1002, nameof(LogError)),
            exception,
            "Manual error log {Sequence}",
            Interlocked.Increment(ref _sequence));
    }

    public void StartContinuousGeneration()
    {
        if (_isRunning)
        {
            return;
        }

        _isRunning = true;
        if (_startSignal.CurrentCount == 0)
        {
            _ = _startSignal.Release();
        }
    }

    public void StopContinuousGeneration()
    {
        _isRunning = false;
    }

    public Task GenerateBurstAsync()
    {
        return Task.Run(() =>
        {
            _ =Parallel.For(
                0,
                5_000,
                index =>
                {
                    logger.Log(
                        index % 100 == 0 ? LogLevel.Warning : LogLevel.Information,
                        new EventId(1003, nameof(GenerateBurstAsync)),
                        "Burst log {Sequence} at index {Index}",
                        Interlocked.Increment(ref _sequence),
                        index);
                });
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));

        while (!stoppingToken.IsCancellationRequested)
        {
            await _startSignal.WaitAsync(stoppingToken);

            while (_isRunning && await timer.WaitForNextTickAsync(stoppingToken))
            {
                var sequence = Interlocked.Increment(ref _sequence);

                if (sequence % 20 == 0)
                {
                    logger.LogError(
                        new EventId(1004, "ContinuousError"),
                        new InvalidOperationException("Simulated periodic failure."),
                        "Continuous error log {Sequence}",
                        sequence);
                }
                else if (sequence % 5 == 0)
                {
                    logger.LogWarning(
                        new EventId(1005, "ContinuousWarning"),
                        "Continuous warning log {Sequence}",
                        sequence);
                }
                else
                {
                    logger.LogInformation(
                        new EventId(1006, "ContinuousInformation"),
                        "Continuous information log {Sequence}",
                        sequence);
                }
            }
        }
    }
}
