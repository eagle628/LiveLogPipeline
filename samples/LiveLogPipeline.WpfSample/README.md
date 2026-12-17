# LiveLogPipeline WPF Sample

LiveLogPipelineをWPFアプリへ組み込むためのサンプルです。Generic Hostでアプリとログパイプラインのライフサイクルを管理し、`ILogger`から受け取ったログをDataGridへ表示します。

## 必要環境

- Windows
- .NET 10 SDK

## 起動

リポジトリのルートで次のコマンドを実行します。

```powershell
dotnet run --project samples\LiveLogPipeline.WpfSample
```

ソリューションの `Debug` / `Release` 構成はサンプルを含む全プロジェクトをビルドします。ライブラリとテストのみをビルドする場合は、リポジトリのルートで次のいずれかを実行します。

```powershell
dotnet build LiveLogPipeline.slnx -c LibraryDebug
dotnet build LiveLogPipeline.slnx -c LibraryRelease
```

## 機能

- Information、Error、例外を含む単発ログの生成
- 定周期の連続ログ生成と停止
- 5,000件の高頻度バーストログ生成
- リアルタイムログ表示
- ログレベルごとの表示フィルター
- 表示件数を2,000件に制限した古い項目の破棄
- スナップショット再読込、表示クリア、表示中ログのクリップボードコピー
- 最下段への自動スクロール切り替え

## WPFとの統合

[App.xaml.cs](App.xaml.cs)でGeneric Hostを構築し、アプリの開始時と終了時に合わせてHostを起動・停止します。WindowとViewModelはDIコンテナから生成します。

[MainWindowViewModel.cs](ViewModels/MainWindowViewModel.cs)は`ILiveLogPipeline.LogBatchReceived`のSafeパスを購読します。イベントハンドラーではログをすぐにUIコレクションへ追加せず、Dispatcherへバッチ配列を渡します。`ObservableCollection`の更新はすべてUIスレッドで行われます。

WPFでは`ReadOnlySpan<LogEntry>`を受け取るFastパスを非同期のDispatcher処理へ持ち出せないため、サンプルはSafeパスを使用します。Fastパスはコールバック内で同期処理を完了できる利用側に適した経路です。

Safeパスから受け取ったバッチと起動時の`GetSnapshot()`に同じログが含まれる場合は、`SequenceId`で重複を除外します。

## 設定

[appsettings.json](appsettings.json)の`Logging:LiveLogPipeline`セクションでパイプラインを設定します。

```json
{
  "Logging": {
    "LiveLogPipeline": {
      "MaxCapacity": 1000,
      "FlushInterval": "00:00:00.100",
      "MaxBatchSize": 100,
      "Mode": "Periodic",
      "MinLogLevel": "Debug"
    }
  }
}
```

`MaxCapacity`はパイプラインが保持する直近履歴の上限です。一方、UIの2,000件上限はサンプル側の表示責務であり、パイプラインの容量とは独立しています。

## 実アプリへの組み込み時の確認事項

- PipelineのSafeイベント購読を必ず解除する
- Dispatcherキューへ渡す処理を短く保つ
- UI表示コレクションの上限をアプリ側で管理する
- アプリ終了時にログ生成処理を停止してからHostを破棄する
- 大量ログ時のDispatcher負荷、表示コレクション更新、フィルター処理をアプリの要求に合わせて調整する
