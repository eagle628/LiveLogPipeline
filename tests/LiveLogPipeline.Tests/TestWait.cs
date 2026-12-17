namespace LiveLogPipeline.Tests;

internal static class TestWait
{
    public static async Task WaitForCountAsync(ILiveLogPipeline pipeline, int expectedCount)
    {
        while (pipeline.Count < expectedCount)
        {
            await Task.Delay(10);
        }
    }

    public static async Task<LogBatchEventArgs> WaitForBatchAsync(ILiveLogPipeline pipeline)
    {
        var completion = new TaskCompletionSource<LogBatchEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        Action<LogBatchEventArgs> handler = args =>
        {
            _ = completion.TrySetResult(args);
        };

        pipeline.LogBatchReceived += handler;

        try
        {
            return await completion.Task;
        }
        finally
        {
            pipeline.LogBatchReceived -= handler;
        }
    }
}
