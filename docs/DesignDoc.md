# LiveLogPipeline設計書

## UseCase検討

Primary(自分の必要性)

- Generic Host 上で動作するデスクトップ・クライアントアプリ（WPF等）において、Microsoft.Extensions.Logging（ILogger）経由で発行されたログを一時的なリングバッファに安全に蓄積し、UI のログ表示画面や診断ビューワーへ高スループット・低アロケーションでバッチ配信するデータパイプライン

----

Second

- 障害・クラッシュ時の「直近ログのスナップショット取得（Pull型）」
- ヘッドレスサービス（Web/Blazor/CLI）におけるリアルタイムストリーミング
- CI/CD や結合テストでのログキャプチャ

## Overview & Motivation

`LiveLogPipeline` は、Generic Host（`Microsoft.Extensions.Logging`）上で動作するアプリケーションにおいて、`ILogger` 経由で発行されたログをインメモリ（リングバッファ）に非ブロッキングで一時保持し、外部（UI や診断処理）が安全かつ低負荷に取り出せるようにするインメモリ・データパイプラインです。

### 解決する課題

- **ロギング側の非ブロッキング性**: 業務スレッドや制御ループが `ILogger.Log` を呼び出した際、UI 描画やロック競合によって呼び出し元スレッドがブロックされることを防ぎます。
- **UI 更新・配信負荷の制御（Push）**: 高頻度に発生するログを 1 件ずつ通知すると UI スレッド（`Dispatcher` 等）が飽和するため、定周期バッチ集約によって差分をまとめて低アロケーションに配信します。
- **オンデマンドな即時取得（Pull）**: 障害発生時やユーザーからの問い合わせ時に、ディスク上のログファイルを探させることなく、メモリ内の直近ログを即座にスナップショット取得・コピーできるようにします。

## Use Cases

### Primary（最優先ユースケース）

- **デスクトップアプリのリアルタイムログ表示（WPF / WinUI / Avalonia 等）**: 画面上のログパネルや診断ビューワーへ低負荷に差分バッチを配信し、アプリの動作状況をリアルタイムに可視化する。
- **ヘッドレス常駐サービスのリアルタイム監視（Web / Blazor / CLI）**: バックグラウンドサービスの稼働状況を、管理画面やストリームへリアルタイムに中継する。

### Secondary（第1級目的として設計に織り込むユースケース）

- **障害・クラッシュ時のフライトレコーダー**: 普段はディスク I/O を発生させずメモリ上に直近 $N$ 件を循環保持し、未処理例外や致命的エラー発生時のみスナップショットを一括ダンプする。
- **ワンクリック診断情報コピー**: エンドユーザーの操作により、直近のメモリ内ログを一括取得してクリップボード等へ出力する。
- **結合テスト・CI でのログキャプチャ**: テスト実行中のログをメモリに保持し、アサーション失敗時のみテスト出力へダンプする。

## Non-Goals（対象外とする責務）

設計の肥大化を防ぐため、以下の責務は本ライブラリのスコープ外とします。

- **永続化・ファイル出力・外部送信（Sink の役割）**: ディスクへの書き出しやローテーション、外部サービスへの送信は行わない（揮発性のインメモリ保持に特化する）。
- **UI コントロール操作・UI スレッドマーシャリング**: `ObservableCollection` への追加・上限トリミング、および `Dispatcher.InvokeAsync` 等のスレッド切り替えは利用側（UI / ViewModel）の責務とする。
- **機密情報のマスキング・アクセス制御**: ログ内容のサニタイズや閲覧権限管理はアプリ側または前段のロガーで行う。
- **長寿命 DI スコープの自動ルーティング（v1 対象外）**: 画面・セッション単位の DI スコープに応じた自動振り分け機能はv1には含めない。ただし、コアエンジン自体は複数インスタンス生成可能な疎結合設計とし、長寿命なScopeに対するPipelineを構築できるような設計とする

## Requirements

### 蓄積・データ構造（Ingestion & Storage）

- `ILogger` からのログデータを直近 `MaxCapacity` 件まで固定長リングバッファに保持する。
  - 容量超過時は最も古いエントリから自動上書き（`DropOldest` 循環）する。
  - 要素型は値型（`readonly record struct LogEntry`）とし、バッファ循環時のヒープ割り当てをゼロにする。
- 書き込み処理（`ILogger.Log`）は呼び出し元スレッドを一切ブロックしない。
  - `System.Threading.Channels`（`BoundedChannel` + `DropOldest`）を介した非ブロッキング書き込みと単一 Consumer 集約を採用する。
- 高負荷時において、`TryWrite`が成功したとしても、リングバッファに必ず書かれるとは可能性については初版では無視する。
  - Channelの容量を`MaxCapacity`以上とするとことでバースト耐性とする。

### 読み出し・配信（Consumption & Delivery）

- リングバッファが確定済み履歴とし、Channel内部やリングバッファにコミットされたなかった変更は履歴ではないとする。
- **Push 型（リアルタイム差分バッチ配信）**:
  - 定周期バッチ集約モード
    - **デフォルトモード**：`Periodic`モード: 最大遅延時間 `FlushInterval` または最大バッチ件数 `MaxBatchSize` 到達でFlush。計測開始時点は、最初のログから計測するものとする。
    - `Debounce`モード：quiet timer を毎ログでリセットする一方、quiet timerが`FlushInterval`到達または最大バッチ件数 `MaxBatchSize` 到達でFlush
      - このモードの場合タイマー競合時は早期Flushされ得る。
  - タイマー制御は決定論的かつ高速な単体テストを実現するため、すべて `TimeProvider`（.NET 8+）経由で実行する。
  - **Fast パス**: コールバック引数に `ReadOnlySpan<LogEntry>` を使用して非同期持ち出しを言語仕様で遮断し、`ArrayPool<LogEntry>` から借りたバッファを通知完了直後に自動返却する。これはCallbackがThrowした場合も同様である。ref structを利用するため、Delegateによる実装となる。
    - バッファ所有権に基づく batch delivery は追加配列割り当てなしにすること。
  - **Safe パス（Async / Dispatcher 互換）**: UI スレッド（`Dispatcher.InvokeAsync`）や非同期タスクへ安全に渡せるよう、バッチごとの独立配列（`ReadOnlyMemory<LogEntry>`）を生成して通知する。専用のcallback引数`LogBatchEventArgs`を持つものとする。
    - Safe はデータのライフサイクルが安全であり、callback 実行自体は同期・短時間完了を前提とする。これを守るため独立配列はライブラリ側では再利用されない。
  - Event購読についてはユーザ側で十分に高速に実装されると想定する。
  - Safe パスでは購読者の同期例外を隔離し、他の購読者も実行する。Fast パスでは購読者の例外を伝播し、後続購読者は保証しない。これは開発時にエラーを解消させるようにユーザに促す。いずれも購読者が起動した非同期処理は管理対象外とする。
    - 開発中にFastパスでのエラーはのぞける前提とし、運用中にFastパスでのエラーは発生しないと仮定して内部実装を行う。もし残存した場合のエラー通知はベストエフォートとする。
  - SafeパスとFastパスはSafeパスを先に実行すること
  - イベント中のエラーについては、内部のOOMなどを避けるためPipelineでは確認不可とする
- **Pull 型（オンデマンド全件取得）**:
  - 途中状態の読み取りは不可とする。
  - **簡便取得用**: 呼び出し時に時系列順の新規配列を生成して返却する（`LogEntry[] GetSnapshot()`）。
  - **ゼロアロケーション用**: 呼び出し元が用意したバッファへ直接書き込む（`int CopyTo(Span<LogEntry> destination)`）。

### フィルタリング・構成・共存性

- 事前フィルタ（`MinLogLevel`、`IncludedEventIds`）をメッセージの文字列フォーマット前に評価し、対象外ログのアロケーションをゼロにする。
  - `IncludedEventIds`が空またはNullの場合は全通過とする。ユーザがオプション設定しない場合からもしくはNullになる可能性が高いため
- `appsettings.json`（Options パターン）からの設定に対応する。動的読み込みはサポートしない。
  - Sectionは`Logging.LiveLogPipeline`とすること。
- `Microsoft.Extensions.Logging` の標準プロバイダモデルに従い、併用する他ロガー（Console / File / Serilog 等）の設定や動作と相互に干渉しないこと。
- BeginScopeについてはNoopでよい

### 責務境界とメモリライフサイクル

- **LiveLogPipeline の責務**: インメモリバッファの容量（`MaxCapacity`）の中で高速に追加されるLogを保持し、Push 通知では直前からの新着差分（Delta）のみを配信する。
  - Deltaについては、前回Flush後のBatchとする。購読者ごとのCursorは持たない。
- **UI / Consumer の責務**: UI 側の表示コレクション（`ObservableCollection` 等）の肥大化防止（最大表示件数のトリミング）は利用側の責務とする。

### インスタンスライフサイクル

- `DisposeAsync` は非同期 API とし、コールバック完了を待ち制御を呼び出し元へ返す。
  - 複数回呼び出しても安全（冪等）とする。
  - 最初の `DisposeAsync` では、次の順でシャットダウン状態へ遷移する。
    1. 新規 `ILogger.Log` の受理を停止する。
    2. Timer を停止し、Channel を完了状態にする。
    3. 保留中の Channel データおよび未FlushのBatchを破棄する。
    4. ライブラリが保持する Fast / Safe 購読者参照を解除する。
    5. Consumer task にキャンセルを通知し、完了を待機する。
  - この破棄は公開APIではなく内部処理とする。
- `Dispose` と並行する `ILogger.Log` は、Dispose開始前に状態確認へ成功したものを含め、Ringへの格納やPush配信が行われない場合がある。ロギング呼び出し元を停止処理でブロックしない。
- Dispose後の `ILogger.Log` / `IsEnabled` は例外を送出せず、`IsEnabled` は `false` を返し、ログは無視する。Host終了中の遅延ログを障害にしないためである。
- ~~Dispose後の `GetSnapshot` / `CopyTo` は `ObjectDisposedException` を送出する~~。
  - GenericHostで管理される前提であれば、Diposeが呼ばれたらインスタンスも消えるはず。ObjectDispoedExceptionが発生したところでそれを使う先がない。
- 開始済みコールバックは同期的に中断できないため、そのユーザーコードが完了するまで保持されてもよい。ライブラリはコールバック完了を待たず、`Dispose` を返す。
  - 既に呼ばれている Safe callback から起動された非同期処理も管理対象外とし、追跡・待機しない。
  - Fast callback が借用バッファを参照している場合、バッファの `ArrayPool` への返却はコールバック復帰後に行う。

## Architecture & Data Flow

コアエンジンは外部状態（`static` 変数等）を持たない独立したインスタンスとして構成し、`LiveLogLoggerProvider` から `Channel` を経て単一の `LiveLogPipelineCore` へ流れる一直線のデータフローとします。

```mermaid
flowchart TD
    subgraph Producers ["各スレッド (App / Background)"]
        Logger["LiveLogLogger.Log(...)"]
        PreFilter{"事前フィルタ<br/>MinLogLevel &amp; IncludedEventIds"}
    end

    subgraph Core ["LiveLogPipelineCore"]
        Channel[("Bounded Channel<br/>(DropOldest)")]
        Consumer["単一 Consumer ループ"]
        Ring["リングバッファ (MaxCapacity)<br/>+ バッチ集約バッファ"]
        Timer["TimeProvider Timer"]
    end

    subgraph Consumers ["利用側 (WPF / Web / Test)"]
        FastPush["Push (Fast): ReadOnlySpan&lt;LogEntry&gt;"]
        SafePush["Push (Safe): LogBatchEventArgs"]
        Pull["Pull: GetSnapshot() / CopyTo()"]
    end

    Logger --> PreFilter
    PreFilter -- "対象外 (即破棄)" --> Drop((Drop))
    PreFilter -- "TryWrite (非ブロッキング)" --> Channel
    Channel --> Consumer
    Consumer--> Ring
    Timer -. "FlushInterval" .-> Ring
    Ring --> FastPush
    Ring --> SafePush
    Ring -. "オンデマンド" .-> Pull
```

## Public API

```csharp
public class LiveLogPipelineOptions
{
    public int MaxCapacity { get; set; } = 200;
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromMilliseconds(100);
    public int MaxBatchSize { get; set; } = 100;
    public BatchMode Mode { get; set; } = BatchMode.Periodic;
    public LogLevel MinLogLevel { get; set; } = LogLevel.Information;
    public HashSet<int>? IncludedEventIds { get; set; }
}

public enum BatchMode
{
    Periodic,
    Debounce
}

public readonly record struct LogEntry(
    long SequenceId,
    DateTimeOffset Timestamp,
    LogLevel LogLevel,
    EventId EventId,
    string Category,
    string Message,
    Exception? Exception = null,
    int ManagedThreadId = 0);

public interface ILiveLogPipeline
{
    public int Count { get; }
    public int Capacity { get; }
    public event Action<LogBatchEventArgs>? LogBatchReceived;
    public event LogBatchSpanAction? LogBatchReceivedFast;
    public LogEntry[] GetSnapshot();
    public int CopyTo(Span<LogEntry> destination);
}
public delegate void LogBatchSpanAction(ReadOnlySpan<LogEntry> entries);
public readonly record struct LogBatchEventArgs(
    ReadOnlyMemory<LogEntry> Entries
);

public static class LiveLogPipelineBuilderExtensions
{
    public static ILoggingBuilder AddLiveLogPipeline(this ILoggingBuilder builder);
    public static ILoggingBuilder AddLiveLogPipeline(this ILoggingBuilder builder, Action<LiveLogPipelineOptions> configure);
}
```

- `ILiveLogPipeline`については、`IAsyncDisposable`を公開しない。GenericHostを前提にライブラリを実装するとし、手動生成は関知しない方針とする。
- `AddLiveLogPipeline` は `LiveLogLoggerProvider` と `ILiveLogPipeline` を同じ `LiveLogPipelineCore` を共有する Singleton として登録する。
