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
サンプラーは **Sampler** で選ぶ。起動時の選択は `generation.json` の `"sampler": "euler_ancestral"` で設定でき、
未指定なら `euler_ancestral`。ほかに `euler`、`dpmpp_2m`、従来の `er_sde` を選べる。
画面での変更はその起動中だけ有効で、設定ファイルは書き換えない。設定ファイルを編集した場合は再起動する。
既存の Modal App で選択を反映させるには、更新後の `server.py` を再デプロイする（モデルの再準備は不要）。

**GPU** は Default（デプロイ時の設定）、L4、A10、L40S、A100-40GB、A100-80GB、H100 から選ぶ。
選択は `%LOCALAPPDATA%\AnimaStudio\gpu.txt` に保存し、次の Generate でのみ適用する。
Default 以外は [Cls.with_options](https://modal.com/docs/reference/modal.Cls#with_options) で指定するため、GPU 変更だけなら再デプロイ不要。
容量は VRAM、金額は [Modal 料金表](https://modal.com/pricing) の GPU 単体の概算米ドル時給（2026-12-23 確認、固定表示）。CPU・メモリ等は別料金。
表示・診断の GPU は要求値であり実際の割り当て結果ではない。

**Keep warm [sec]** は生成後の待機時間の目安を整数秒（2〜3600）で指定する。
`generation.json` の `"keepWarmSeconds": 60` が初期値（省略時も60秒）。
次回生成時に GPU と一緒に `scaledown_window` へ反映し、再デプロイは不要。
生成結果を受信してからの推定残り秒数を表示し、次の生成開始でリセットする。
通信時間や Modal の縮退判断により実際の解放時刻とはずれる。待機中も GPU 等の料金が発生し、
設定を変えると別構成になり前のコンテナが残る場合がある。

**Notify when in background** は背面・最小化中の生成成功と失敗を Windows 通知で知らせる。
手動キャンセル時は通知しない。クリックで起動中のウィンドウを復元・アクティブ化する。
**Include image preview** がオンなら成功通知に縮小画像を付ける。プロンプトは含めない。
縮小画像は `%LOCALAPPDATA%\AnimaStudio\notification-*.png` に一時保存し、次の生成時と通常終了時に
通知とともに削除を試みる。異常終了時には残る場合がある。画面共有中などはプレビューをオフにする。
両項目は `settings.json` の `notifyOnCompletion` と `includePreview` で初期値を指定できる（既定は両方 true）。
待機秒数と通知の画面での変更は設定ファイルに書き戻さない。
管理者権限での起動や Windows の通知設定により通知が表示されない場合がある。

Call ID が表示されたら **Cancel** でその呼び出しの停止を要求できる。
停止確認後、例として L4 から A10 に変え、入力を維持したまま再生成できる（Seed が -1 なら再抽選）。
停止未確認や失敗の場合は、再送前に必ず Dashboard で対象の終了を確認する。自動再送はしない。

**Generate** で生成すると、取得した画像が自動でプレビューに表示される。
**Save PNG As…** を押し、Windows の保存ダイアログで保存先とファイル名を選ぶ。
ダイアログをキャンセルしてもプレビューは残り、次の生成を始めるかアプリを閉じるまでは再度保存できる。

**Open Modal Dashboard** は生成中も利用できる。Modal が受理すると画面に Call ID が表示される。
エラー時は **Copy Diagnostics** でエラーコード・対象環境と App・要求 ID・取得できた Call ID をコピーできる。
ボタンが使えない場合は読み取り専用の Diagnostics 欄から選択してコピーする。
受理は GPU の割り当てや実行開始を意味しないので、割り当てやキャンセルの結果は Dashboard で確認する。
接続先の Modal App・環境・管理画面用ワークスペースは、`settings.example.json` を
`%LOCALAPPDATA%\AnimaStudio\settings.json` にコピーして設定できる。

```json
{
  "modalApp": "anima-studio",
  "modalEnvironment": "main",
  "modalWorkspace": ""
}
```

`modalWorkspace` にワークスペースの URL 上の名前を設定すると対象 App を直接開く。
未設定なら Modal のアプリ一覧を開く。`modalEnvironment`（既定 `main`）と
`modalApp`（既定 `anima-studio`）は、呼び出し先と管理画面の両方に使われる。
環境変数 `ANIMA_MODAL_APP` / `ANIMA_MODAL_ENVIRONMENT` / `ANIMA_MODAL_WORKSPACE` が
非空で設定されている場合は、一時的な上書きとして `settings.json` より優先される。
設定ファイルを編集した場合は再起動する。

既存のキューに影響させず GUI を検証する場合は、既存 Volume を使う別名 App をデプロイし、
GUI の接続先をその名前にする。L40S で試す例（ワークスペース名は自分のものに置換）：

```powershell
$env:ANIMA_DEPLOY_GPU = 'L40S'
.venv\Scripts\modal deploy --env main --name anima-studio-gui-check server.py
Remove-Item Env:ANIMA_DEPLOY_GPU
# %LOCALAPPDATA%\AnimaStudio\settings.json を設定して起動
# {
#   "modalApp": "anima-studio-gui-check",
#   "modalEnvironment": "main",
#   "modalWorkspace": "your-workspace"
# }
dotnet run --file Studio.cs
```

検証後、不要になった別名 App は停止する。元 App の待機要求は別 App のデプロイでは取り消されない。

入力は標準入力経由で渡し、画像と入力は Modal 側でも処理される。クラウドへ送れない情報は入力しない。
PNG へのワークフロー埋め込みは無効。アプリのログは
`%LOCALAPPDATA%\AnimaStudio\events.jsonl`。発生時刻・要求 ID・工程・経過ミリ秒・結果を記録し、
本文・認証・画像・子プロセスの生ログは出さない。lookup はデプロイ先の解決、method は生成メソッドの解決、enqueue はリクエスト受付、
remote は結果待ち。enqueue に記録する Modal 呼び出し ID (`fc-…`) で、Modal 側の実行開始やキュー待ちを確認する。
lookup で対象が見つからない場合は、同じ認証で環境と App の存在を読み取り専用で確認する。
環境・App が見つからない場合、App があって Studio の解決に失敗した場合、追加確認も失敗した場合を別のコードで表示する。
管理画面用のワークスペース設定はリンク先であり、SDK の認証先を切り替えるものではない。
アプリ側の実行結果と Modal の呼び出し結果は別で、Modal が成功でも画像生成エラーの場合がある。

Modal 側の構造化ログでは、setup は起動準備、startup は ComfyUI 起動、submit はグラフ受付、
history / execute はモデル実行、read は PNG 読取を表す。各工程の開始を記録するので強制終了時も最後の工程を照合できる。
起動失敗時は取得できた範囲で例外種別、ComfyUI 内のコード位置、短い診断コードを追加する。
Modal 側ログの要求 ID はハイフンなし。公開前にログや設定を差分に含めていないか確認する。

サーバー既定は L4、最大1コンテナ、アイドル縮退設定15秒（GUI からは指定秒数で上書き）。
構成ごとに独立してスケールするため、全構成合計で1台には制限されない。
生成処理の上限600秒、クライアントは15分で待機終了。
ブリッジは結果を14分待ち、タイムアウト時には対象の呼び出しにキャンセルを送る。
画面を閉じたり待機が終了してもリモート停止は保証されない。再送前に Dashboard で実行状況を確認する。
初回と連続生成で各1枚を保存し、画像・所要時間・縮退後の利用額を確認。
月額はコールド起動込みのセッション単価×月の回数にビルド・保管などの費用を足して判断する。
現時点で実費・実機動作は未検証。
