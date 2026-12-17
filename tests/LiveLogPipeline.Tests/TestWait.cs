namespace LiveLogPipeline.Tests;

internal static class TestWait
{
    public static async Task WaitForCountAsync(ILiveLogPipeline pipeline, int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        while (pipeline.Count < expectedCount)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    public static async Task<LogBatchEventArgs> WaitForBatchAsync(ILiveLogPipeline pipeline)
    {
        var completion = new TaskCompletionSource<LogBatchEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        Action<LogBatchEventArgs> handler = args =>
        {
            completion.TrySetResult(args);
        };

        pipeline.LogBatchReceived += handler;

        try
        {
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            pipeline.LogBatchReceived -= handler;
        }
    }
}
