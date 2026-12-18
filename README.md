# LiveLogPipeline

`LiveLogPipeline` は、`Microsoft.Extensions.Logging` から出力されたログを、インメモリのリングバッファへ非ブロッキングで蓄積する .NET ライブラリです。直近ログのスナップショット取得と、差分ログのバッチ通知を提供します。

## 特徴

- `ILogger` を既存のロギング構成に追加するだけで利用可能
- `MaxCapacity` 件の直近ログを古い順に保持し、容量超過時は最も古いログを破棄
- バッチを定周期またはデバウンスで配信
- UI や非同期処理へ安全に渡せる Safe パス
- `ReadOnlySpan<LogEntry>` で低アロケーション処理を行う Fast パス
- `GetSnapshot()` と `CopyTo(Span<LogEntry>)` による Pull 取得
- Generic Host の終了と同じライフサイクルで停止
- Console、File、Serilog などの他のロギングプロバイダーと併用可能

対象は .NET 10 です。

> [!NOTE]
> ログはメモリ内にだけ保持されます。ファイル出力、外部送信、ログの永続化はこのライブラリの責務ではありません。

## 導入

リポジトリからソースを参照する場合は、アプリケーションのプロジェクトに参照を追加します。

```powershell
dotnet add YourApp.csproj reference src\LiveLogPipeline\LiveLogPipeline.csproj
```

Generic Host でログプロバイダーを登録します。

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

`AddLiveLogPipeline()` は、パイプラインとロガープロバイダーを DI に Singleton として登録します。`ILiveLogPipeline` は次のように解決できます。

```csharp
var pipeline = host.Services.GetRequiredService<ILiveLogPipeline>();
```

## 設定

### appsettings.json

`Logging:LiveLogPipeline` セクションを使用します。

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

設定ファイルだけを使う場合は、引数なしで登録できます。

```csharp
builder.Services.AddLogging(logging =>
{
    logging.AddLiveLogPipeline();
});
```

実行時の動的な設定再読み込みはサポートされません。

### オプション

| プロパティ | 既定値 | 説明 |
| --- | ---: | --- |
| `MaxCapacity` | `200` | 保持する直近ログの最大件数 |
| `FlushInterval` | `100 ms` | バッチ通知を行うまでの時間 |
| `MaxBatchSize` | `100` | 1 バッチの最大件数 |
| `Mode` | `Periodic` | `Periodic` または `Debounce` |
| `MinLogLevel` | `Information` | このレベル以上のログを受け付ける |
| `IncludedEventIds` | `null` | 受け付ける `EventId`。`null` または空ならすべて受け付ける |

`MinLogLevel` と `IncludedEventIds` はメッセージの文字列フォーマット前に評価されます。対象外のログではフォーマッターが呼ばれません。

`MaxCapacity` は 1 から `int.MaxValue / 2`、`FlushInterval` は 1 ミリ秒から 1 日、`MaxBatchSize` は 1 から `int.MaxValue` で指定してください。無効な値は Options の検証でエラーになります。

## ログの生成

通常の `ILogger` を使います。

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

リングバッファには次の `LogEntry` 情報が保持されます。

- `SequenceId`: パイプライン内で採番された単調な連番
- `Timestamp`: ログ生成時の UTC タイムスタンプ
- `LogLevel`
- `EventId`
- `Category`
- `Message`
- `Exception`
- `ManagedThreadId`

## Push: リアルタイムバッチ通知

Push 通知は前回の Flush 後に処理された差分だけを含みます。購読者ごとのカーソルはありません。

### Safe パス

UI の Dispatcher、非同期処理、通常のイベントハンドラーへ渡す場合は `LogBatchReceived` を使います。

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

Safe パスではバッチごとに独立した配列が作成され、イベント引数の `ReadOnlyMemory<LogEntry>` として渡されます。購読者の同期例外は隔離され、後続の購読者も呼び出されます。

Safe パスは、コールバック終了後もデータを保持したり、Dispatcher へ非同期に引き渡したりできる経路です。コールバック自体は短時間で終了させ、実際の UI 更新は利用側で適切なスレッドへマーシャリングしてください。

### Fast パス

コールバック内で同期的に完了する低アロケーション処理には `LogBatchReceivedFast` を使います。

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

`ReadOnlySpan<LogEntry>` は借用バッファを参照し、コールバックから非同期に持ち出せません。コールバックから戻った後、バッファは `ArrayPool<LogEntry>` に返却されます。コールバックが例外を送出した場合もバッファは返却されますが、例外は伝播し、後続の購読者は保証されません。

Safe パスと Fast パスの両方に購読者がいる場合、Safe パスが先に呼び出されます。いずれの経路でも、購読者が自身で起動した非同期処理はパイプラインの管理対象外です。

### バッチモード

- `Periodic`: 最初のログから `FlushInterval` を計測し、期限または `MaxBatchSize` 到達時に Flush します。途中でログが追加されてもタイマーはリセットされません。
- `Debounce`: ログごとに待機時間をリセットし、`FlushInterval` の無通信期間が経過するか、`MaxBatchSize` に到達すると Flush します。

## Pull: 直近ログの取得

### 独立した配列として取得

```csharp
LogEntry[] snapshot = pipeline.GetSnapshot();

foreach (var entry in snapshot)
{
    Console.WriteLine(entry.Message);
}
```

戻り値は呼び出し時点の履歴を時系列順で含む独立配列です。

### 呼び出し側のバッファへコピー

```csharp
LogEntry[] buffer = ArrayPool<LogEntry>.Shared.Rent(pipeline.Capacity);
try
{
    int count = pipeline.CopyTo(buffer);
    ReadOnlySpan<LogEntry> entries = buffer.AsSpan(0, count);

    // ここで entries を同期的に処理する
}
finally
{
    ArrayPool<LogEntry>.Shared.Return(buffer, clearArray: true);
}
```

コピー先の長さが `pipeline.Count` 未満の場合、`ArgumentException` が発生します。戻り値はコピーされた件数です。

## WPF などの UI への組み込み

`LogBatchReceivedFast` の Span を Dispatcher へ非同期で渡してはいけません。UI では Safe パスを購読し、`ReadOnlyMemory<LogEntry>` を Dispatcher へ渡します。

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

UI 表示コレクションの更新、最大表示件数の制限、古い項目のトリミングは利用側の責務です。起動時の `GetSnapshot()` と購読直後の Push に重複が生じ得るため、必要に応じて `SequenceId` で除外してください。

実際の WPF 構成例は [WPF サンプル](samples/LiveLogPipeline.WpfSample/README.md) と [MainWindowViewModel](samples/LiveLogPipeline.WpfSample/ViewModels/MainWindowViewModel.cs) を参照してください。

## ライフサイクル

Generic Host から解決された `ILiveLogPipeline` は Host と同じ DI ライフサイクルで破棄されます。一般的には、パイプラインを手動で破棄する必要はありません。

```csharp
await host.StartAsync();

// アプリケーションを実行

await host.StopAsync();
await host.DisposeAsync();
```

停止中は新しいログの受理が止まり、タイマーと購読者参照が解除されます。停止時に Channel または未 Flush のバッチに残っているデータは破棄されるため、必要なログは事前に `GetSnapshot()` で取得するか、別の永続化 Sink にも記録してください。

イベント購読者が保持している状態を明示的に解放する必要がある場合は、アプリケーション側でイベントを解除してください。停止後の `ILogger.Log` は無視され、`IsEnabled` は `false` を返します。

## 負荷時の挙動

- `ILogger.Log` はロックや購読者コールバックの完了を待たず、非同期キューへ書き込みを試みます。
- 内部 Channel は `DropOldest` です。高負荷時にキューまたはリングバッファの古いログが失われる可能性があります。
- `LogBatchReceived` の購読者は高速に処理する必要があります。重い処理は利用側のキュー、Dispatcher、ワーカースレッドへ引き渡してください。
- リングバッファの確定済み履歴だけが `GetSnapshot()` と `CopyTo()` から取得されます。Channel で処理待ちのログはスナップショットに含まれません。
- `BeginScope` の状態は `LogEntry` に保持されません。
- 機密情報のマスキングやアクセス制御はアプリケーションまたは前段のロギング構成で行ってください。

## ビルドとテスト

```powershell
dotnet build LiveLogPipeline.slnx -c Debug
dotnet test LiveLogPipeline.slnx -c Debug
```

ライブラリとテストだけをビルドする場合:

```powershell
dotnet build LiveLogPipeline.slnx -c LibraryDebug
```

## 関連ドキュメント

- [設計書](docs/DesignDoc.md)
- [WPF サンプル](samples/LiveLogPipeline.WpfSample/README.md)

## ライセンス

[MIT License](LICENSE)
