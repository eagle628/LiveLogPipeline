# LiveLogPipeline 自動テスト方針

## 目的

自動テストは、次の3点を重視して設計する。

1. コアロジックの不具合を、Generic Hostを起動せず高速に検出する。
2. `ILogger`、DI、HostedService、Scopeなどの接続不良を利用形態に近い構成で検出する。
3. 並行性、破棄、時刻依存、メモリ保持の境界を、再現可能な方法で検証する。

Generic Hostを使用したこと自体を結合テストの定義とはしない。ただし、Host、DI、MEL、バックグラウンドワーカーを同時に動かすテストは、単体テストとは分離する。

## テストレベル

### 単体テスト

1つの型または密接に関連する少数の型を直接生成し、公開契約または内部上重要な振る舞いを検証する。

- Generic Hostを使用しない。
- 実時間を待たない。
- 外部I/Oを使用しない。
- 依存先はフェイク、スタブ、`FakeTimeProvider`などで制御する。
- 失敗原因を対象コンポーネントに絞り込めること。

### コンポーネントテスト

実際のDI登録やMELを通して、複数コンポーネントの接続点を検証する。

- ServiceCollectionまたはGeneric Hostを使用できる。
- ネットワーク、ファイル、実UIは使用しない。
- 1回のテストで検証する機能は1つに絞る。
- 実時間ではなく、可能な限り差し替えた`TimeProvider`を使用する。

### 統合テスト

ライブラリ利用者に近いHostの起動から終了まで、データフロー全体を検証する。

- `ILogger`のログ生成からProvider、Channel、Router、Pipeline、イベント配信までを通す。
- HostのStart/StopまたはDisposeを含める。
- Root/Scoped両方のライフタイムとルーティングを検証する。
- 単体テストで十分な挙動を重複して検証しない。

## テストプロジェクト

### `tests/LiveLogPipeline.UnitTests`

対象のクラスを直接生成し、Hostと実時間に依存しないテストを配置する。

| 対象 | 主なテスト内容 |
| ---- | ---- |
| `LiveLogPipelineCore` | 空配列、容量の2冪切り上げ、リングバッファの上限、DropOldest、`Count`、`Capacity` |
| Snapshot/Copy | 時系列順、コピー件数、循環位置を跨ぐコピー、空状態、コピー先不足での例外 |
| Batching | `MaxBatchSize`到達での即時Flush、Periodic、Debounce、空Flush |
| Fast Path | `ReadOnlySpan`での通知、内容と順序、複数購読者、例外隔離、貸出バッファの回収 |
| Safe Path | 独立配列による通知、内容と順序、通知後の配列有効性、複数購読者、例外隔離 |
| Dispose | 破棄後のPush、タイマー停止、バッファ解放、イベント解除、重複Dispose |
| `LiveLogLogger` | `LogLevel`、`IncludedEventIds`、空メッセージ、`Exception`、スレッドID、時刻 |
| `LiveLogScopeContext` | スコープ生成、ネスト、LIFO Dispose、非LIFO Dispose、二重Dispose、子フローへの伝播 |
| Options validation | 0以下・上限超過の容量、0以下の`FlushInterval`、0以下の`MaxBatchSize` |
| `LiveLogRouter` | `SequenceId`、Rootへの配信、Scope ID一致時のみのScoped配信、破棄 |

並行性に関するテストは対象を絞り、競合を再現するためにカウンタ、同期プリミティブ、CancellationTokenなどを使う。任意の`Task.Delay`や繰り返しの偶然待ちは使用しない。

### `tests/LiveLogPipeline.IntegrationTests`

公開APIと登録処理を、利用者と同じ入口から検証する。

コンポーネントテストと統合テストのフォルダを分ける。

```text
IntegrationTests/
  Components/
  Host/
```

| 対象 | 主なテスト内容 |
| ---- | ---- |
| `AddLiveLogPipeline()` | Provider、Root Pipeline、Router、Scope Context、`TimeProvider`の登録 |
| MELの接続 | `ILogger<T>`から書き込み、カテゴリ別フィルタ、Provider別`LogLevel` |
| Options | コードによる設定、設定セクションからのバインド、起動時検証 |
| Generic Host | Start、ログ出力、Flush、Stop、Disposeの一連のライフサイクル |
| Rootルーティング | 全ログがRoot Pipelineへ到達すること |
| Scopedルーティング | Scope内ログがRootと該当Scopeの双方へ届き、他Scopeには届かないこと |
| DI Scope | Scopeから取得したPipelineがDI Scope破棄時に解放されること |
| 非同期実行フロー | Scope内で開始された処理へScope IDが伝播し、破棄後の旧Scope宛てログが無視されること |
| 複数Scope | 同一フローのネストと、UI上で非LIFOに発生し得るScopeの挙動 |

Hostを使うテストでは、テストごとに独立したServiceProviderまたはHostを生成し、`await using`で必ず破棄する。

## 既存テストプロジェクトからの移行

現在の`LiveLogPipeline.Tests`は、実テストの追加時に次の2プロジェクトへ分離する。

```text
tests/
  LiveLogPipeline.UnitTests/
  LiveLogPipeline.IntegrationTests/
```

両プロジェクトともxUnitを使用する。テストフレームワークを分けないことで、実行方法とチーム内の記述方法を統一する。

## 時刻・非同期・並行性の扱い

- 時刻に依存する処理には`TimeProvider`を注入する。
- 時刻進行が必要なテストには`FakeTimeProvider`を使い、必要な分だけ手動で進める。
- 単純なFlush完了待ちには「無制限の`Task.Delay`」を使わず、タイムアウト付きの明示的な同期点を使う。
- 統合テストの待機には短い上限時間を設け、タイムアウト時の状態が分かるメッセージを出す。
- 並行性テストでは固定シードの入力または開始同期を使い、再実行で結果が変わらないようにする。

## 主要な契約ごとの必須テスト

| 契約 | 必須観点 |
| ---- | ---- |
| 保持上限 | 上限未満、ちょうど上限、上限超過、長時間の上限超過 |
| バッファ順序 | 通常、循環一周、循環を複数回越えた状態 |
| バッチ通知 | 時間、件数、Debounce、空、購読者なし、購読者例外 |
| Safe/Fast配信 | 同じ順序、同じ内容、例外時も他購読者へ通知 |
| Pull | SnapshotとCopyToの整合性、コピー先不足、並行読取 |
| SequenceId | 単調増加、Root/Scopedで同値、DropOldestによる欠落を前提にした範囲 |
| フィルタ | `None`、境界LogLevel、EventId未指定、空集合、対象・対象外 |
| Scope | Rootのみ、単一Scope、ネスト、非LIFO破棄、破棄済みScope |
| Dispose | 冪等性、購読解除、タイマー停止、Host終了待ち |
| Provider登録 | 重複登録を避けること、構成なしでも解決できること |

## 運用ルール

- Arrange-Act-Assertを基本とする。
- 1テストにつき、説明的な1つの振る舞いを検証する。
- テスト名は`<対象>_<条件>_<期待結果>`を推奨する。
- 境界値、空状態、異常系、並行アクセスを、対象機能の正常系とセットで追加する。
- テストは単体テストを先に実行し、通過後に統合テストを実行する。
- 時間待ち、環境依存、Port依存、順序依存、共有状態への依存を避ける。
- 実装のprivateメンバーや配列サイズなどの内部詳細を直接検証しない。
- 内部型を単体テストする必要がある場合は、`InternalsVisibleTo`による限定的な可視化を優先し、リフレクションは使わない。
- パフォーマンス測定とメモリアロケーション測定は通常の単体・統合テストと分離し、将来必要になった時点でベンチマークプロジェクトにする。

## 実行順序

```powershell
dotnet test tests\LiveLogPipeline.UnitTests\LiveLogPipeline.UnitTests.csproj
dotnet test tests\LiveLogPipeline.IntegrationTests\LiveLogPipeline.IntegrationTests.csproj
```

CIでは両プロジェクトを必須とし、ローカル開発中は変更箇所に近いテストを優先して実行する。最終確認ではソリューション全体のテストを実行する。

## 初回実装の優先順

1. `LiveLogPipelineCore`の保持、Snapshot、CopyTo。
2. `LiveLogPipelineCore`のPeriodic/Debounceとイベント契約。
3. Loggerのフィルタと`LogEntry`生成。
4. `AddLiveLogPipeline()`から`ILogger`を通す統合テスト。
5. RouterとRoot/Scoped配信。
6. ScopeContextのネスト、非同期伝播、非LIFO Dispose。
7. Host終了と並行Dispose。

この順序では、最も不具合の影響範囲が広いデータ保持・配信契約を先に固定し、その後でDIやHostの接続を検証する。
