# LiveLogPipeline設計書

## UseCase検討

Primary(自分の必要性)

- Generic Host 上で動作するデスクトップ・クライアントアプリ（WPF等）において、Microsoft.Extensions.Logging（ILogger）経由で発行されたログを一時的なリングバッファに安全に蓄積し、UI のログ表示画面や診断ビューワーへ高スループット・低アロケーションでバッチ配信するデータパイプライン

----

Second

- 障害・クラッシュ時の「直近ログのスナップショット取得（Pull型）」
- ヘッドレスサービス（Web/Blazor/CLI）におけるリアルタイムストリーミング
- CI/CD や結合テストでのログキャプチャ

## Requirements検討

### 蓄積・データ構造 (Ingestion & Storage)

- `Microsoft.Extensions.Logging` の `ILogger` からのログデータを直近 N 件までインメモリに保管する。
  - バッファ上限（MinimumRetainedEntryCount）超過時は、最も古いエントリから自動破棄（DropOldest 循環）する。
- 書き込みはロックフリー指向の設計とする。ただし初期フェーズでは厳密なロックフリーは必須としない（テスト整備後に最適化する）。
  - `ILogger.Log` は `System.Threading.Channels` の `TryWrite`（待機を伴わない書き込み）を用い、呼び出し元スレッドを待機でブロックしない。
  - 初期フェーズでは実装コストと安全性を優先し、内部バッファ（Channel）経由の単一 Consumer 集約パイプライン構成とする。
  - 将来的な最適化（$2^n$ シーケンス配列直書き）への差し替えを見据え、外部インターフェース（`ILiveLogPipeline`）は内部構造に依存しない設計とする。
- 保持する`LogEntry`レコードは値型想定

### 読み出し・配信 (Consumption & Delivery)

- 保管されたログデータを取り出すことができる（Pull および Push の両対応）。
  - **Push（リアルタイム配信）**:
    - 定周期バッチ集約（Periodic Batching / Throttle: 最大遅延時間 N ms または 最大保持件数 M 件に達したらフラッシュ）を基本とし、オプションとして `Debounce`（ログ静止時のみフラッシュ）への切り替えを可能とする
    - 時間経過やタイマー駆動の処理は、決定論的かつ高速な単体テストを実現するため、すべて `TimeProvider`（.NET 8+）経由で実行すること。
      - `TimeProvider` は LiveLogPipeline のコンストラクタ注入で受け取る（DI 既定は `TimeProvider.System`、テストでは `FakeTimeProvider` に差し替える）。
  - **購読者（イベントハンドラ）の契約**:
    - ハンドラは Consumer スレッド上で同期的に呼び出されるため、高速であること。UI への反映は `Dispatcher` へ受け渡すだけにする。
    - ハンドラは購読者ごとに try/catch で呼び出し、1 つの例外が Worker や他の購読者を停止させない。
    - ハンドラが遅い場合も Producer はブロックされず、Channel の DropOldest により古いログが失われる。
    - Dispose 時は Channel を Complete し、Consumer の終了を待つ。以降はイベントを発火しない。
  - **Push における取り出しメモリ方針**:
    - Mode A (Delta): 直前の通知からの更新分のみを取得
      - Fast パス (Zero-Allocation):
        - コールバックに `ReadOnlySpan<LogEntry>` を使用し、非同期持ち出しを言語仕様（ref struct）で物理的に遮断。
        - 通知用バッファは `ArrayPool<LogEntry>` を活用し、イベント終了直後にライブラリが自動回収する。
      - Safe パス (Async/Dispatcher 互換):
        - 非同期処理や Dispatcher.InvokeAsync への安全な引き渡しを目的とし、バッチごとの独立配列（`LogEntry[]` / `ReadOnlyMemory<LogEntry>`）生成を許容する。
    - Mode B (Snapshot): 初版ではイベント配信は Delta のみとし、全件取得は Pull の `GetSnapshot()` に統合する（Options に配信モード項目は設けない）。
  - **Pull（オンデマンド取得）におけるメモリ方針**:
    - 手軽な取得用: 呼び出し時に新しいスナップショット配列を生成して返却（`LogEntry[] GetSnapshot()`）。
    - ゼロアロケーション用: 呼び出し側が渡したバッファへ直接書き込み（`int CopyTo(Span<LogEntry> destination)`）。
      - destination が不足する場合はErrorとする（開発時点でわかるべき内容）。
    - Pull は書き込みと競合しても途中状態を返さない一貫したスナップショットとする（同期方式は実装時に確定。短い排他区間は許容する）。

### フィルタリングと開発者体験 (Filtering & DX)

- ログのフィルタリングが可能となり、インメモリに保存する対象範囲を指定できること（`CategoryName`, `LogLevel`, `EventId` 等）。
- 開発用ログとユーザー向けログを別々の `ILogger` インスタンスに分けて実装しなくてよいこと。
  - 単一の `ILogger<T>` から発行されたログに対し、`EventId` 等のタグを用いてインメモリ保存対象を透過的に選別できること。
- `Microsoft.Extensions.Logging` の Provider 独立フィルタ機能および本ライブラリ固有の Options（`IncludedEventIds` 等）により、ファイル出力（FileLogger）など他のログプロバイダの設定や動作と相互に干渉・依存しないこと。

### 構成・設定 (Configuration)

- 保管上限件数、バッチフラッシュ間隔、フィルタ条件などを `appsettings.json`（Options パターン）やコードから設定可能とする。

### 責務境界とメモリライフサイクル

- **LiveLogPipeline の責務**:
  - インメモリバッファの容量（MinimumRetainedEntryCount = N）を最低容量として保証し、超過時は DropOldest で自動破棄する。
  - 外部への Push 通知は Delta 配信に従って安全にディスパッチし、LiveLogPipeline 内部のメモリ量を、ログ流量に依存せず設定上限（MinimumRetainedEntryCount・Channel 容量・バッチ上限）で一定に保つ。
  - 「低アロケーション」の対象は配信側（バッチ・Fast パス）とする。Producer 側の `Message` フォーマットによる割り当ては避けられない。また `Exception` への参照はバッファ内で保持される。
- **UI / Consumer の責務**:
  - UI 側の表示リスト（`ObservableCollection` 等）の肥大化を防ぐため、UI 側での最大表示件数の制御は ViewModel / UI 側の責務とする。
  - （例: UI 側でバッチ差分を追加後、`while (Logs.Count > MaxViewCount) Logs.RemoveAt(0);` を行う運用を標準とする）

### サービスライフタイムとスコープ分離要件

- **Root（Singleton）パイプライン**:
  - アプリケーション全体のログを集約・保持する `ILiveLogPipeline` を提供すること。
- **Scoped パイプライン**:
  - 特定の画面（Window / Tab）や業務セッションの生存期間に連動する `IScopedLiveLogPipeline` を提供すること。
  - スコープの Dispose と連動して、内部バッファおよび購読が自動的に解放・クリーンアップされること。
  - 生成時に `AsyncLocal` へ自身の ScopeId を設定し、Dispose 時に生成前の値（ネスト時は親スコープ、なければ null）へ戻す。
- **ログのルーティング**:
  - スコープ内で発生したログは、原則として「Scoped パイプライン」と「Root パイプライン」の双方に安全に配信されること。

## PublicAPI検討

### `LogEntry`

```csharp
public readonly record struct LogEntry(
    long SequenceId,          // 一意連番（内部制御兼、行キー）
    DateTimeOffset Timestamp, // 発生日時
    LogLevel LogLevel,        // ログレベル
    EventId EventId,          // フィルタ・タグ用
    string Category,          // 出力元クラス名など
    string Message,           // フォーマット済み本文
    Exception? Exception = null,
    int ManagedThreadId = 0);
```

`long SequenceId`は、Consumer が dequeue 時に採番する単調増加の一意な連番とする（欠落・フィルタ除外により連続は保証しない）。UI の行キー、Pull と Push 差分の重複排除（`SequenceId > last`）、DropOldest による欠落検知に利用できるため Public にする。Root と Scoped パイプラインは同一の SequenceId を共有する。また将来の配列直書き実装でも内部で必要となる。

### `ILiveLogPipeline`

```csharp
namespace LiveLogPipeline;

/// <summary>
/// インメモリログの蓄積、リアルタイムバッチ通知（Push）、オンデマンド取得（Pull）を提供するパイプライン。
/// </summary>
public interface ILiveLogPipeline : IDisposable
{
    // =========================================================================
    // 状態・メタデータ
    // =========================================================================

    /// <summary>現在バッファ内に保持されている有効なログ件数を取得します。</summary>
    int Count { get; }

    /// <summary>
    /// 実際に確保されたバッファ容量を取得します。
    /// MinimumRetainedEntryCount を満たすよう、2 の累乗へ切り上げた件数です。
    /// </summary>
    int Capacity { get; }

    // =========================================================================
    // Push 型（リアルタイム配信）
    // =========================================================================

    /// <summary>
    /// [Safe パス] 定周期バッチごとに新着ログを通知するイベント。
    /// 配列は独立して割り当てられているため、UI スレッド（Dispatcher.InvokeAsync）や非同期タスクへ安全に渡せます。
    /// </summary>
    event Action<LogBatchEventArgs>? LogBatchReceived;

    /// <summary>
    /// [Fast パス] 定周期バッチごとに新着ログを通知するゼロアロケーションイベント。
    /// ReadOnlySpan を引数に取るため非同期への持ち出しは言語仕様（ref struct）で遮断され、
    /// ハンドラ完了直後にバッファが即座に回収・再利用されます。
    /// </summary>
    event LogBatchSpanAction? LogBatchReceivedFast;

    // =========================================================================
    // Pull 型（オンデマンド取得）
    // =========================================================================

    /// <summary>
    /// 現在バッファに保持されているすべてのログエントリの配列スナップショットを取得します。
    /// </summary>
    /// <returns>時系列順に並んだログエントリの新規配列。</returns>
    LogEntry[] GetSnapshot();

    /// <summary>
    /// 現在バッファに保持されているログエントリを、呼び出し元が用意したバッファへ直接コピーします（アロケーションフリー）。
    /// </summary>
    /// <param name="destination">コピー先の Span 領域。</param>
    /// <returns>実際に書き込まれたログ件数。</returns>
    int CopyTo(Span<LogEntry> destination);
}

/// <summary>
/// Fast パス用のデリゲート（ref struct を渡すため言語仕様上必須）。
/// </summary>
public delegate void LogBatchSpanAction(ReadOnlySpan<LogEntry> entries);

/// <summary>
/// Safe パス用のイベント引数。
/// </summary>
public readonly record struct LogBatchEventArgs(
    ReadOnlyMemory<LogEntry> Entries
);

/// <summary>
/// 特定のスコープ（画面・セッション）に閉じたログのみを蓄積・配信するパイプライン。
/// スコープの破棄（Dispose）と連動して購読やバッファが解放されます。
/// </summary>
public interface IScopedLiveLogPipeline : ILiveLogPipeline
{
    // 固有プロパティは何も持たせない！
    // （ILiveLogPipeline と同じ操作ができるが、Scoped ライフタイムであることを型で表現する）
}
```

- Note
  - `Clear()`もありかと考えたが、ユースケース上ログを消す用途がないと考えたため初版では不要。
    - 特に実装コストの上昇もあるのでメリットが薄いと考える。
  - `GetSnapshot();`の返り値については、`ReadOnlyMemory<LogEntry>`案もあるが、実用上`LogEntry[]`のほうが使いやすい
    - 表示用Log配列の初期値として使えるのは一般的に`LogEntry[]`になる。`ReadOnlyMemory`は`IEnumerable`を実装していないため。

### Options

```csharp
namespace LiveLogPipeline;

public sealed class LiveLogOptions
{
    // =========================================================================
    // 1. バッファ・容量
    // =========================================================================

    /// <summary>
    /// インメモリに保持する最低保証ログ件数（デフォルト: 1024）。
    /// 上限超過時は DropOldest（最も古いログから自動破棄）されます。
    /// </summary>
    public int MinimumRetainedEntryCount { get; set; } = 1024;

    // =========================================================================
    // 2. バッチ・フラッシュ
    // =========================================================================

    /// <summary>
    /// バッチ通知を行う間隔（デフォルト: 100ms）。Debounce モードでは「ログ静止とみなす時間」として用い、
    /// ログが途切れず続く場合も MaxBatchSize 到達時は強制的にフラッシュする。
    /// </summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// 時間経過を待たずに即座にフラッシュを行う最大保持ログ件数（デフォルト: 100）。
    /// </summary>
    public int MaxBatchSize { get; set; } = 100;

    /// <summary>
    /// バッチ集約のモード（デフォルト: Periodic）。
    /// </summary>
    public BatchMode Mode { get; set; } = BatchMode.Periodic;

    // =========================================================================
    // 3. フィルタリング
    // =========================================================================

    /// <summary>
    /// 最小ログレベル（デフォルト: LogLevel.Information）。
    /// </summary>
    public LogLevel MinLogLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// 保存対象とする EventId.Id のホワイトリスト。
    /// null または空の場合はすべての EventId を通します。
    /// appsettings.json からの [ 1001, 1002 ] バインドに対応します。
    /// </summary>
    public HashSet<int>? IncludedEventIds { get; set; }
}

public enum BatchMode
{
    Periodic,
    Debounce
}
```

- note
  - カスタムの判定デリゲート（`Func<LogEntry, bool> Filter`）は初版では設けない。
    - カテゴリ・ログレベル単位の制御は、MEL 標準の `AddFilter<LiveLogProvider>(...)` および `appsettings.json` の `Logging:<Provider>:LogLevel` で行える。
    - 本ライブラリの Options は、MEL 標準では扱えない `EventId` による絞り込み（`IncludedEventIds`）と `MinLogLevel` のみを持つ。
    - 例外型・スレッド等による選別の要望が出た時点で、`(Category, LogLevel, EventId)` を入力とする軽量なデリゲートとして追加を検討する。
  - フィルタの適用順: MEL 標準フィルタ（Provider 別の `AddFilter` / `LogLevel` 設定）→ `MinLogLevel` → `IncludedEventIds`（いずれも Producer 側）。

### HostExtensions

```csharp
namespace Microsoft.Extensions.Logging;

public static class LiveLogLoggingBuilderExtensions
{
    /// <summary>
    /// LiveLogPipeline をロギングパイプラインおよびサービスコンテナに登録します。
    /// </summary>
    public static ILoggingBuilder AddLiveLogPipeline(
        this ILoggingBuilder builder,
        Action<LiveLogOptions>? configure = null);
}
```

## DataFlow検討

```mermaid
flowchart TD
    subgraph Producers ["各スレッド (App / UI / Background)"]
        Logger["ILogger&lt;T&gt;.Log(...)"]
        ScopeCtx["AsyncLocal / DI Scope Context"]
    end

    subgraph Ingestion ["1. Ingestion (Lock-Free / Zero-Alloc Filter)"]
        PreFilter{"事前フィルタ<br/>MinLogLevel &amp; IncludedEventIds"}
        SeqGen["内部エントリ構築<br/>(Timestamp / ScopeId 付与、SequenceId は未採番)"]
        Channel[("System.Threading.Channels<br/>(Bounded / DropOldest)")]
    end

    subgraph Consumer ["2. Single Background Consumer"]
        Worker["LiveLogPipelineManager<br/>(Background Worker Loop)<br/>SequenceId 採番"]
    end

    subgraph Pipelines ["3. Storage &amp; Batching (Root &amp; Scoped)"]
        RootPipe["Root Pipeline (Singleton)<br/>リングバッファ + バッチ集約"]
        ScopedPipe["Scoped Pipeline (DI Scope)<br/>リングバッファ + バッチ集約"]
    end

    subgraph Delivery ["4. Delivery (Push &amp; Pull)"]
        FastPath["Fast パス: ArrayPool 貸出<br/>LogBatchReceivedFast(ReadOnlySpan)"]
        SafePath["Safe パス: 独立配列確保<br/>LogBatchReceived(LogBatchEventArgs)"]
        PullPath["Pull: GetSnapshot() / CopyTo()"]
    end

    Logger --> PreFilter
    PreFilter -- "対象外 (即破棄)" --> Drop((Drop))
    PreFilter -- "通過" --> SeqGen
    ScopeCtx -. "発行元の ScopeId を付与" .-> SeqGen
    SeqGen -- "TryWrite (非ブロッキング)" --> Channel

    Channel --> Worker
    Worker --> RootPipe
    Worker -- "ScopeId 一致時のみ" --> ScopedPipe

    RootPipe & ScopedPipe --> FastPath
    RootPipe & ScopedPipe --> SafePath
    RootPipe & ScopedPipe -. "オンデマンド取得" .-> PullPath
```

- Note
  - ScopeIDはPublicAPIとしては公開しないように決めているが、LoggerがSingletonになるようになっているので、Scope情報の受け渡し方法を設計する必要がある。現段階では `AsyncLocal<T>` を候補とするが、採用方式はWPF / WinFormsの実測後に確定する。
  - ScopePipeline の生成時に `AsyncLocal` へ Set し、Dispose で直前の値（なければ null）に戻す。注意点:
    - `Set` は呼び出し元の同期コンテキストで行う（async メソッド内の `Set` は呼び出し元へ伝わらない）。
    - Dispose 後も、既に値を引き継いだ非同期フローには古い ScopeId が残り得るため、Consumer は Dispose 済み Scoped パイプライン宛てのログを無視する。
  - AsyncLocalベース案は候補にすぎず、UIイベントの操作元を識別できるとは限らない。同じUIスレッド上の異なるViewではアンビエントな値が混在し得るため、実測で妥当性を確認する。
  - SequenceId は Producer 側の `Interlocked` ではなく、単一 Consumer が dequeue 後に採番する。採番とChannel書き込みが非アトミックなため、Producer 側採番では Channel 内の順序と SequenceId 順が入れ替わり得るのを避けるため。
  - `AsyncLocal<T>`はライブラリ向けのやべえ機能なので[TIPS](note/async-local-tips.md)にメモを入れた

### 実装時に確定する事項（未決）

- **Scope判定方式**: 同一UIスレッド上で複数Window / Tabが存在すると、後から設定されたアンビエントなScopeIdが別Viewのイベント処理へ付与される可能性があり、非LIFO Disposeでも復元が崩れる可能性が高い。`AsyncLocal<T>` を標準方式として先に固定せず、WPF / WinFormsサンプルで実際の挙動を確認する。並存画面を判別できない場合は、View / ViewModelが所属するRootまたはScoped DIコンテナ、`ILogger<T>`、Pipelineから接続先を取得する方式を優先する。
- **登録と生成**: `AddLiveLogPipeline` が登録する対象（Provider、Root パイプライン、Worker は `IHostedService`）と Scoped パイプラインの生成手段（DI スコープ / ファクトリ）、Scoped 個別の Options の要否。ホスト起動前のログは Channel に溜める。
- **Channel**: 初期実装は容量 100・`DropOldest` とする。Consumer が追いつかない場合は未処理の古いログが失われ、継続的な過負荷では欠落が続く。SequenceId は dequeue 後に採番するため、Channel で捨てられた件数は ID の欠番からは分からない。容量の設定項目、`MinimumRetainedEntryCount` との関係、欠落件数カウンタの公開要否は OPT として検討する。アプリ終了時は未処理分を破棄してよい。
- **設定バインド**: appsettings.json セクションへのバインド方法と、`AddFilter<T>` に使う Provider 型 / エイリアス名。`IncludedEventIds` は `EventId.Id` のみで判定する。
- **内部型**: Channel 用の内部ラッパー（ScopeId 付き、SequenceId 未採番）。
- **その他**: `ILiveLogPipeline.Dispose` を Root に公開してよいか（Scoped のみに持たせる案あり）、`ManagedThreadId` は Producer スレッドで取得する、Safe パスの配列は購読者がいない場合は生成しない。

### WPF / WinForms における ExecutionContext 挙動の検証サンプル

`AsyncLocal<T>` による ScopeId の伝播は、通常の単体テストでは再現しにくいUIフレームワーク固有の ExecutionContext と SynchronizationContext の相互作用を受ける。特に「同じUIスレッド上に複数画面がある」「イベントハンドラから非同期処理を開始する」「Dispatcher / Control.Invoke 経由で別の実行コンテキストへ戻る」といった場面では、アンビエントな ScopeId が操作元Viewと一致しない可能性が高い。

`ExecutionContext` の一般的な伝播だけを確認しても、「現在どのViewの操作か」は判定できない。したがって、自動テストとは別に、WPFとWindows Formsそれぞれで実際のUIメッセージループを使い、ExecutionContextの伝播が要件を満たすかを確認すると同時に、Root / Scoped ViewModelから判定する方式を比較する最小サンプルを用意する。実測前に `AsyncLocal<T>` を仕様として確定しない。

#### サンプル構成

```text
samples/
  LiveLogPipeline.ExecutionContext.Wpf/
  LiveLogPipeline.ExecutionContext.WinForms/
```

サンプルは本番向けUI機能ではなく、Scoped Pipeline の実装方式を確定するための調査用アプリケーションとする。両サンプルでは次の情報を同じ形式で画面またはログへ表示する。

- 操作元の画面 / Scope 名
- 現在認識している ScopeId（Public API ではなく診断用の内部値）
- 呼び出し元の ManagedThreadId
- 実行前後の `SynchronizationContext` の型
- UIスレッドへの復帰前後で ScopeId が維持されたか
- Scope Dispose 前後の ScopeId
- Root と各 Scoped Pipeline に実際に到達したログ
- ログ発行時に使用した Logger / ViewModel の生成元DI Scope
- ViewModelに注入したPipelineと、実際にログが到達したPipelineの一致

#### 必須確認シナリオ

| シナリオ | 確認内容 |
| ---- | ---- |
| UIスレッド上の同期ログ | 現在の画面の ScopeId と一致すること。複数画面操作でUIスレッド共有時の値を確認すること |
| `await`後のログ | UI SynchronizationContext 復帰後も ScopeId が維持されること |
| `ConfigureAwait(false)` | 続行スレッド変更後も ScopeId が維持され、UI表示処理とは独立していること |
| `Task.Run` / ThreadPool | 子実行フローへ ExecutionContext が流れ、呼び出し元の ScopeId が伝播すること |
| `Dispatcher.InvokeAsync` / `Control.Invoke` | UIスレッドへの再入場時に渡される ExecutionContext と ScopeId を確認すること |
| 複数Window / Tab / Form | 最後に生成したScopeの値が、他画面のイベント処理へ誤って付与されないこと |
| ネストしたScope | 内側Dispose時に親Scopeへ復元され、最後のDisposeでnullへ戻ること |
| 非LIFO順Dispose | 後に生成したScopeを残したまま親Scopeを破棄した場合の挙動を確認すること |
| Scope破棄後の非同期継続 | 古い ScopeId を継承した処理が、破棄済みScoped Pipelineへ配送されないこと |
| UIの閉鎖とHost終了 | Window / FormのDispose、Scoped Pipeline、DI Scope、Hostの終了順で例外や配送漏れがないこと |

複数の画面またはタブを同一UIスレッド上で操作できる構成を必須とし、各操作ボタンからログを発行する。結果を目視だけに頼らず、Scope名、期待Scope、実際のScope、ThreadIdを含む診断一覧を画面へ残す。

同じ操作を次の2方式で実行し、結果を比較できるようにする。

1. アンビエント方式: Singleton Loggerから現在の `AsyncLocal<T>` 値を参照してScopeを判定する。
2. 所有関係方式: 各ViewModelを生成したDI Scopeから `IScopedLiveLogPipeline` および必要な `ILogger` を取得し、そのViewModel固有の出力先またはScope識別子を使用する。

通常、最上位のViewModel / アプリケーションサービスはRootに、Window / Tab / Documentに対応するViewModelは個別のDI Scopeに所属させる。Singleton LoggerだけからScopeを推測するのではなく、ViewModelの生成元DI Scopeをログ発行時にも参照できるかを調査する。ViewModelが破棄されるまでの期間に、保持するLogger / PipelineとDI Scopeの寿命を一致させる必要がある。

#### 判断基準

AsyncLocalベースの方式を採用するには、少なくとも次の条件を満たす必要がある。

1. 非同期処理とThreadPoolへの遷移で、開始元Scopeが意図通り維持される。
2. 同じUIスレッド上で操作しても、UI画面のイベント処理が他画面の ScopeId を誤って参照しない。
3. 非LIFOなDisposeを含め、Scopeの生存期間と付与先が利用者から予測可能である。
4. ViewModel単位のScopeと、Root / Scoped Pipelineへの実際の配送先が一致する。
5. Dispose済みScopeから継承した実行フローのログが、Rootへは到達しても破棄済みScoped Pipelineへは配送されない。

アンビエント方式が複数Window / Tab / Formで条件1〜4を満たせない場合は採用しない。その場合はViewModelが所属するDI Scopeまたは明示的なScopeオブジェクトを情報源として、次の方式を検討する。

- `ILogger.BeginScope` を各操作単位で設定する。
- Window / Tabごとの明示的な Logger をファクトリから生成する。
- ViewModel生成時に `IScopedLiveLogPipeline` またはScope識別子を注入し、ログ送信経路とScopeの所有関係を同一にする。
- UI操作へ ScopeId を明示的に渡す。
- UIフレームワーク固有のDispatcher / `SynchronizationContext` とScopeを対応付ける。

このサンプルは、ExecutionContextの言語仕様を確認するだけでなく、UIスレッドからのログが正しいRoot / Scoped Pipelineへ届くかを実地検証する調査物である。通常のCI自動テストの代替とはしないが、Scope判定方式を確定するための設計ゲートとする。各シナリオの実測結果、採用した方式、採用しなかった理由、および代表的なViewModel / Windowの利用例をリポジトリへ残す。

## 自動テスト方針

自動テストのレベル分類、プロジェクト構成、各コンポーネントのテスト対象、および初回実装の優先順は [TestingStrategy.md](TestingStrategy.md) に定義する。

## 設計判断：Event Dispatch & Concurrency Design (Safe / Fast Paths)

### 同期ディスパッチと順序保証（TOCTOU・追い越し防止）

- **採用方針**:
  - イベント発火（`LogBatchReceived` / `LogBatchReceivedFast`）は、`LiveLogPipelineCore` の内部ロック（`lock (_lock)`）を保持したまま同期的に実行する。
- **採用理由（Why）**:
  - ロック外でイベントを発火する構造にすると、タイマー満了スレッド（`FlushCallback`）と上限到達スレッド（`Push`）がロック解放直後にすれ違い、新しいバッチが古いバッチを追い越して通知される（順序逆転 / TOCTOU）リスクが生じるため。
  - 内部ロック内で「バッチの切り出し」から「ハンドラ呼び出し」までを直列化することで、追加のワーカースレッドや待機キューを増やさずに厳密な FIFO 順序と `ReadOnlySpan<LogEntry>` のシングルスレッド実行を保証する。

### Safe パスのメモリ所有権と非同期互換性

- **設計意図**:
  - Safe パス（`LogBatchReceived`）はバッチごとに独立したヒープ配列（`LogEntry[]`）を生成して `LogBatchEventArgs` で引き渡す。
  - これにより、配列の参照寿命を気にせず `Dispatcher.InvokeAsync`、`Task.Run`、または `async void` イベントハンドラへ安全に持ち出すことができる。
- **例外隔離**:
  - 購読者側の例外でパイプライン本体や他の購読者への通知が停止しないよう、`GetInvocationList()` で購読者ごとに個別の `try-catch` で隔離する。

### 購読者側の利用規約（トレードオフ）

- **ハンドラ内でのブロッキング禁止**:
  - イベントはパイプラインの内部ロック内で同期呼び出しされるため、購読側で重たい同期処理を行わないこと。重い処理や UI 更新を行う場合は、受け取った配列の参照をそのまま非同期処理（`Dispatcher.InvokeAsync` 等）へ逃がしてハンドラ自体は即座に制御を返すこと。
- **デッドロック回避**:
  - イベントハンドラ内で別スレッドの完了を同期待機（`.Wait()` / `.GetResult()`）し、その別スレッドから同一パイプラインの `GetSnapshot()` や `CopyTo()` を呼び出すとデッドロックが発生するため禁止とする。
- **`async void` 購読時の例外処理**:
  - `async void` ハンドラを登録した場合、最初の `await` に到達した時点でロックは即座に解放されるが、`await` 再開後に発生した例外はライブラリ側の `try-catch` では捕捉できないため、購読者側でハンドラ全体を `try-catch` すること。
