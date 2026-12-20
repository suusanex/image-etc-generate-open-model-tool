# image-etc-generate-open-model-tool
オープン系モデルを使って画像などを生成するための便利ツール。まずはModalやRunPodのようなGPU能力を貸し出すサービスを想定して作る。

## Anima Studio（Windows・画像のみ）

Microsoft.UI.Reactor の専用画面から Anima Aesthetic 1.1 で1枚ずつ生成する。
公開 Web エンドポイントは設けず、同じワークスペースの [Modal SDK](https://modal.com/docs/reference/modal.Cls)
から認証付きで呼び出す。ComfyUI はコンテナ内のループバックだけで動かす。
Google 連携や VM 操作は不要。動画・他社 GPU は対象外。

### ローカル準備と自動テスト

Windows 11 x64、.NET 11 SDK、Windows App SDK 2.2 のランタイム、Python 3.12 と uv を用意。
以下はすべてリポジトリ直下の PowerShell で実行する。

```powershell
uv venv --python 3.12 .venv
uv pip install modal==1.7.1
dotnet build Studio.cs
dotnet run --file Checks.cs
.venv\Scripts\python -m unittest -v
```

合成入力・代替プロセス・模擬 API で検証する。Volume を利用できない旨の local 実行警告は想定内。
認証・モデル取得・GUI 操作・GPU 実行は含まない。

### マージ後の初回セットアップ（ここから課金の可能性あり）

1. Modal のアカウントと専用ワークスペースを用意。最新の料金・規約と
   [モデル](https://huggingface.co/circlestone-labs/Anima)の利用条件を確認する。
   Usage & Billing で予算・支出上限を確認し、月3,000〜4,000円の範囲で為替・税に余裕を持って設定する。
   通知だけを強制停止とみなさない。支出を制御できない場合は実行を見送る。
2. 下記で認証し、CPU でモデル3点を Volume に配置してからデプロイする。
   認証は SDK 管理のままにする。モデルの再配置時も prepare 後に再デプロイする。

```powershell
.venv\Scripts\modal setup
.venv\Scripts\modal run server.py::prepare
.venv\Scripts\modal deploy server.py
```

### 起動と保存

`dotnet run --file Studio.cs` で起動。任意で `generation.example.json` を
`%LOCALAPPDATA%\AnimaStudio\generation.json` にコピー（親フォルダーがなければ作成）すると起動時に読み込む。
正プロンプトは必須。幅・高さは64〜2048の8の倍数、Steps は1〜100、CFG は0〜100（小数点はピリオド）。
Seed は -1 で毎回ランダム、固定するなら表示された非負整数を入力する。
Generate でプレビューし、次の生成前に Save PNG で「ピクチャ」内の AnimaStudio へ保存する。
同期フォルダーになっていないか確認すること。

入力は標準入力経由で渡し、画像と入力は Modal 側でも処理される。クラウドへ送れない情報は入力しない。
PNG へのワークフロー埋め込みは無効。アプリのログは
`%LOCALAPPDATA%\AnimaStudio\events.jsonl`。発生時刻・要求 ID・工程・経過ミリ秒・結果を記録し、
本文・認証・画像・子プロセスの生ログは出さない。lookup は認証とデプロイ先、remote は呼び出し、
startup は ComfyUI 起動、submit はグラフ受付、history / execute は実行、read は PNG 読取を確認。
Modal 側ログの id はハイフンなし。公開前にログや設定を差分に含めていないか確認する。

L4 は最大1コンテナ、アイドル縮退設定15秒。生成処理の上限600秒、クライアントは15分で待機終了。
画面を閉じたり待機が終了してもリモート停止は保証されない。再送前に Dashboard で実行状況を確認する。
初回と連続生成で各1枚を保存し、画像・所要時間・縮退後の利用額を確認。
月額はコールド起動込みのセッション単価×月の回数にビルド・保管などの費用を足して判断する。
現時点で実費・実機動作は未検証。
