# LiveLogPipeline

`LiveLogPipeline` is a .NET library that captures logs emitted through `Microsoft.Extensions.Logging`, stores them in an in-memory ring buffer without blocking producers, and provides both snapshots and batched delta delivery.

## Features

- Add it to an existing logging configuration with a single call
- Retain the latest `MaxCapacity` logs in chronological order and discard older entries when the buffer is full
- Deliver batches periodically or with debounce behavior
- Use a Safe path for UI dispatchers, asynchronous consumers, and regular event handlers
- Use a Fast path with `ReadOnlySpan<LogEntry>` for low-allocation synchronous processing
- Pull logs with `GetSnapshot()` or `CopyTo(Span<LogEntry>)`
- Follow the Generic Host disposal lifecycle
- Coexist with Console, File, Serilog, and other logging providers

The library targets .NET 10 and uses Microsoft.Extensions 10.0.10 as its minimum dependency version. Its tests also run with Microsoft.Extensions 11.

> [!NOTE]
> Logs are stored only in memory. Persistence, file output, and external delivery are not responsibilities of this library.

## Installation

After the package is published to NuGet.org, install it with:

```powershell
dotnet add YourApp.csproj package LiveLogPipeline
```

For a prerelease, specify its version with `--version`.

When referencing the repository source, add a project reference to your application:

```powershell
dotnet add YourApp.csproj reference src\LiveLogPipeline\LiveLogPipeline.csproj
```

Register the logging provider with the Generic Host:

```csharp
using LiveLogPipeline;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddLogging(logging =>
{
    logging.AddLiveLogPipeline(options =>
    {
        options.MaxCapacity = 500;
        options.FlushInterval = TimeSpan.FromMilliseconds(100);
        options.MaxBatchSize = 50;
        options.Mode = BatchMode.Periodic;
        options.MinLogLevel = LogLevel.Information;
    });
});

using var host = builder.Build();
await host.RunAsync();
```

`AddLiveLogPipeline()` registers the pipeline and logger provider as singletons. Resolve `ILiveLogPipeline` from DI as follows:

```csharp
var pipeline = host.Services.GetRequiredService<ILiveLogPipeline>();
```

## Configuration

### appsettings.json

Use the `Logging:LiveLogPipeline` section:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information"
    },
    "LiveLogPipeline": {
      "MaxCapacity": 500,
      "FlushInterval": "00:00:00.100",
      "MaxBatchSize": 50,
      "Mode": "Periodic",
      "MinLogLevel": "Information",
      "IncludedEventIds": [1001, 1002]
    }
  }
}
```

When using only configuration-file values, register the provider without arguments:

```csharp
builder.Services.AddLogging(logging =>
{
    logging.AddLiveLogPipeline();
});
```

Runtime configuration reload is not supported.

### Options

| Property | Default | Description |
| --- | ---: | --- |
| `MaxCapacity` | `200` | Maximum number of retained recent log entries |
| `FlushInterval` | `100 ms` | Time before a pending batch is delivered |
| `MaxBatchSize` | `100` | Maximum number of entries in one batch |
| `Mode` | `Periodic` | `Periodic` or `Debounce` |
| `MinLogLevel` | `Information` | Minimum log level accepted by the pipeline |
| `IncludedEventIds` | `null` | Accepted event IDs; `null` or an empty set accepts all IDs |

`MinLogLevel` and `IncludedEventIds` are evaluated before the message formatter runs. The formatter is not invoked for filtered-out logs.

`MaxCapacity` must be between 1 and `int.MaxValue / 2`. `FlushInterval` must be between 1 millisecond and 1 day. `MaxBatchSize` must be between 1 and `int.MaxValue`. Invalid values are rejected by options validation.

## Emitting Logs

Use the standard `ILogger` API:

```csharp
public sealed class Worker(ILogger<Worker> logger)
{
    public void Run()
    {
        logger.LogInformation(
            new EventId(1001, "WorkerStarted"),
            "Worker started at {StartedAt}",
            DateTimeOffset.UtcNow);
    }
}
```

Each retained `LogEntry` contains:

- `SequenceId`: A monotonically increasing sequence number assigned by the pipeline
- `Timestamp`: The UTC timestamp at the time the log was emitted
- `LogLevel`
- `EventId`
- `Category`
- `Message`
- `Exception`
- `ManagedThreadId`

## Push: Real-Time Batch Delivery

Push delivery contains only entries processed after the previous flush. It does not maintain a separate cursor for each subscriber.

### Safe path

Use `LogBatchReceived` when forwarding entries to a UI dispatcher, asynchronous processing, or a regular event handler:

```csharp
void Subscribe(ILiveLogPipeline pipeline)
{
    pipeline.LogBatchReceived += OnLogBatchReceived;
}

void Unsubscribe(ILiveLogPipeline pipeline)
{
    pipeline.LogBatchReceived -= OnLogBatchReceived;
}

void OnLogBatchReceived(LogBatchEventArgs args)
{
    foreach (LogEntry entry in args.Entries.Span)
    {
        Console.WriteLine(entry.Message);
    }
}
```

The Safe path creates an independent array for each batch and delivers it through the `ReadOnlyMemory<LogEntry>` event argument. Synchronous exceptions from one subscriber are isolated so that later subscribers are still invoked.

The Safe path can retain batch data after the callback returns or pass it asynchronously to a dispatcher. The callback itself should finish quickly; perform UI updates on the appropriate thread.

### Fast path

Use `LogBatchReceivedFast` for low-allocation processing that completes synchronously inside the callback:

```csharp
void OnBatch(ReadOnlySpan<LogEntry> entries)
{
    foreach (var entry in entries)
    {
        ProcessImmediately(entry);
    }
}

pipeline.LogBatchReceivedFast += OnBatch;
pipeline.LogBatchReceivedFast -= OnBatch;
```

The `ReadOnlySpan<LogEntry>` references a borrowed buffer and cannot escape the callback. The buffer is returned to `ArrayPool<LogEntry>` after the callback returns, including when the callback throws. Exceptions propagate from the Fast path, and later subscribers are not guaranteed to run.

When both paths have subscribers, the Safe path runs first. Work started asynchronously by a subscriber is not managed by the pipeline.

### Batch modes

- `Periodic`: Measures `FlushInterval` from the first entry in a batch. Additional entries do not reset the timer. The batch is delivered when the interval expires or `MaxBatchSize` is reached.
- `Debounce`: Resets the timer for every entry. The batch is delivered after a quiet period of `FlushInterval` or when `MaxBatchSize` is reached.

## Pull: Reading Recent Logs

### Independent array

```csharp
LogEntry[] snapshot = pipeline.GetSnapshot();

foreach (var entry in snapshot)
{
    Console.WriteLine(entry.Message);
}
```

The returned array contains the committed history in chronological order at the time of the call and is independent of the pipeline's storage.

### Copy into caller-owned storage

```csharp
LogEntry[] buffer = ArrayPool<LogEntry>.Shared.Rent(pipeline.Capacity);
try
{
    int count = pipeline.CopyTo(buffer);
    ReadOnlySpan<LogEntry> entries = buffer.AsSpan(0, count);

    // Process entries synchronously here.
}
finally
{
    ArrayPool<LogEntry>.Shared.Return(buffer, clearArray: true);
}
```

If the destination is shorter than `pipeline.Count`, `CopyTo` throws an `ArgumentException`. The return value is the number of copied entries.

## WPF and Other UI Frameworks

Do not pass the Fast path span to a dispatcher asynchronously. For UI consumers, subscribe to the Safe path and pass its `ReadOnlyMemory<LogEntry>` to the dispatcher:

```csharp
private readonly Dispatcher _dispatcher;

public LogViewModel(ILiveLogPipeline pipeline)
{
    _dispatcher = Dispatcher.CurrentDispatcher;
    pipeline.LogBatchReceived += OnLogBatchReceived;
}

private void OnLogBatchReceived(LogBatchEventArgs args)
{
    ReadOnlyMemory<LogEntry> batch = args.Entries;
    _ = _dispatcher.BeginInvoke(
        DispatcherPriority.Background,
        () => AppendToUi(batch));
}
```

Updating UI collections, limiting displayed entries, and trimming old items are the consumer's responsibility. A startup `GetSnapshot()` and an initial Push batch can overlap, so use `SequenceId` to suppress duplicates when necessary.

See the [WPF sample](https://github.com/eagle628/LiveLogPipeline/tree/main/samples/LiveLogPipeline.WpfSample) and [MainWindowViewModel](https://github.com/eagle628/LiveLogPipeline/blob/main/samples/LiveLogPipeline.WpfSample/ViewModels/MainWindowViewModel.cs) for a complete example.

## Lifecycle

An `ILiveLogPipeline` resolved from a Generic Host is disposed with the host. You generally do not need to dispose it manually.

```csharp
await host.StartAsync();

// Run the application.

await host.StopAsync();
await host.DisposeAsync();
```

During shutdown, new logs stop being accepted, and timers and subscriber references are released. Data still waiting in the channel or in an unflushed batch is discarded. If those logs are required, read them with `GetSnapshot()` before shutdown or send them to a separate persistent sink.

Consumers should unsubscribe from events when they own resources that need explicit cleanup. After shutdown, `ILogger.Log` calls are ignored and `IsEnabled` returns `false`.

## High-Load Behavior

- `ILogger.Log` attempts a non-blocking write to the internal asynchronous queue without waiting for locks or subscriber callbacks.
- The internal implement uses `DropOldest`. Under load, older queued entries or ring-buffer entries can be discarded.
- `LogBatchReceived` subscribers should be fast. Move expensive work to a consumer-owned queue, dispatcher, or worker thread.
- `GetSnapshot()` and `CopyTo()` only return committed ring-buffer history; entries still waiting in the channel are not included.
- Scope state is not retained in `LogEntry` because `BeginScope` is a no-op.
- Mask sensitive data or enforce access control in the application or an upstream logging configuration.

## Build and Test

```powershell
dotnet build LiveLogPipeline.slnx -c Debug
dotnet test LiveLogPipeline.slnx -c Debug
```

To build only the library and tests:

```powershell
dotnet build LiveLogPipeline.slnx -c LibraryDebug
```

The solution includes two test projects that share the same test code: one uses Microsoft.Extensions 10 and the other uses version 11. Running tests for the solution executes both projects automatically. Running an individual test project executes only its configured version.

Both projects check the same behavioral expectations, including Host integration, configuration binding and validation, logging filters, and message delivery. Passing tests do not guarantee compatibility with every future version.

`Microsoft.Extensions.TimeProvider.Testing` is a test-only package with a separate versioning scheme; it remains on its 10.x release for both runs.

## Publishing

The `Publish` GitHub Actions workflow publishes manually using NuGet Trusted Publishing:

1. In NuGet.org, create a Trusted Publishing policy for the package owner with repository owner `eagle628`, repository `LiveLogPipeline`, and workflow file `Publish.yml`. Allow publishing new packages and new versions of `LiveLogPipeline` as needed. The workflow does not use a GitHub environment.
2. Push a tag such as `v1.0.0` or `v1.0.0-preview1` pointing to the exact commit to release.
3. From GitHub Actions, run `Publish` and enter the tag. The workflow tests the tagged commit with Microsoft.Extensions 10 and 11, packs it with 10 as the minimum dependency, strips the `v` to obtain the package version, and publishes it to NuGet.org.

The workflow must exist on the default branch before it can be run manually. Existing package versions cannot be overwritten; use a new version for each release. Protect the workflow and release tags against unauthorized changes.

## Related Documentation

- [Design document](https://github.com/eagle628/LiveLogPipeline/blob/main/docs/DesignDoc.md)
- [WPF sample](https://github.com/eagle628/LiveLogPipeline/tree/main/samples/LiveLogPipeline.WpfSample)

## License

[MIT License](https://github.com/eagle628/LiveLogPipeline/blob/main/LICENSE)
