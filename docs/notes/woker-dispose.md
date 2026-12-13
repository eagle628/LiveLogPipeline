# クラス内部でバックグラウンド処理を持つ場合の停止処理

C# において内部でバックグラウンド Task（ワーカーループやコンシューマー）を持つクラスの Dispose 実装には、用途や同期/非同期の要件に応じた代表的なパターンがある。

1. `IAsyncDiposable`による非同期待機
2. `IDisposable` での「同期待機（タイムアウト付き）」（汎用・DIコンテナ向け）
3. Fire-and-Forget 停止（完了を待たずにキャンセル通知だけ投げる）
4. ハイブリッド実装（`IDisposable` と `IAsyncDisposable` の両対応）

## 非同期待機

最近の標準。基本これを使うべきと思われる。

```csharp
public sealed class BackgroundWorker : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;
    private int _disposed;

    public BackgroundWorker()
    {
        _workerTask = RunLoopAsync(_cts.Token);
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(100, token);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常終了
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _cts.CancelAsync(); // .NET 8+ (それ以前は _cts.Cancel())
        await _workerTask.ConfigureAwait(false);
        _cts.Dispose();
    }
}
```

## 汎用

`IDisposable` のみを要求するフレームワークや、同期コンテキストでの破棄が必要な場合に使われるパターンです。無限ハングを防ぐため、Wait(TimeSpan) で上限を設けるのが定石です。UIスレッド上で使おうとするとデッドロックするので、ちゃんとスレッドプールに逃がすなりの非同期鉄則が必要になってくる。

```csharp
public sealed class SyncSafeWorker : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;
    private int _disposed;

    public SyncSafeWorker()
    {
        // ConfigureAwait(false) を徹底し、同期コンテキストへの復帰デッドロックを防ぐ
        _workerTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts.Cancel();

        try
        {
            // 無限ハング防止のためタイムアウト付きで待機
            _workerTask.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // OperationCanceledException 等を握りつぶす（Disposeでは例外を投げない鉄則）
        }
        finally
        {
            _cts.Dispose();
        }
    }
}
```

## Fire-and-Forget

メリットとしてはデッドロックやタイムアウト待機の遅延が 0ms（完全ゼロ） になる。一方で、内部ループが Dispose 抜けた直後にもう数マイクロ秒動く可能性があるため、ループ内で破棄済みリソース（Timer や Stream 等）を触る場合は `ObjectDisposedException` を防ぐ配慮が必要。

```csharp
public sealed class FireAndForgetWorker : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>();
    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // 1. 入り口を閉じてループを自然終了へ導く
        _channel.Writer.TryComplete();
        _cts.Cancel();

        // 2. Task の完了は待たず、リソースだけ後始末する
        // （ループ側が抜けきった後に CTS を破棄したい場合は ContinueWith を使う）
        _cts.Dispose();
    }
}
```

もし、Managed範囲で`CancellationToken`をDisposeしたい場合は、以下のパターンを組む。StaticなエリアにClosureを組んであげてDisposeさせる形式。ここまでしなくても自然と消えそうではあるが。

```csharp
_cts.Cancel();

_ = _processingTask.ContinueWith(
    static (task, state) =>
    {
        try
        {
            if (task.IsFaulted)
            {
                // 何らかの方法で外部通知
            }
        }
        finally
        {
            ((CancellationTokenSource)state!).Dispose();
        }
    },
    _cts,
    CancellationToken.None,
    TaskContinuationOptions.ExecuteSynchronously,
    TaskScheduler.Default);
```

## ハイブリッド実装

ライブラリとして公開する場合に最も親切なパターンです。await using されたら非同期で綺麗に待ち、同期 using されたらタイムアウト付き（または完了待ちなし）で安全に抜けます。直接的にユーザがそのDisposeを管理しないといけないケースの場合はこれにしないとだめそう。

```csharp
public sealed class HybridWorker : IDisposable, IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;
    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts.Cancel();
        _workerTask.Wait(TimeSpan.FromSeconds(2));
        _cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _cts.CancelAsync();
        await _workerTask.ConfigureAwait(false);
        _cts.Dispose();
    }
}
```

## 結論

今回のケースはGenericHostによる管理のみが相当だったので、`IAsyncDisposable`による対応とした。もし今後パフォーマンスが必要になってきたらFire-And-Forgotを検討するでよいと考える。
