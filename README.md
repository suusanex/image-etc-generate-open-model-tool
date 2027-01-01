# image-etc-generate-open-model-tool
オープン系モデルを使って画像などを生成するための便利ツール。まずはModalやRunPodのようなGPU能力を貸し出すサービスを想定して作る。

## Anima Studio（Windows・画像のみ）

Microsoft.UI.Reactor の専用画面から Anima 系モデルとプリセットを選んで連続生成し、サムネイル一覧と別ウィンドウプレビューで確認・保存する。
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

### スタブ実行・GUI 検証（Modal / Python 不要）

実サーバーを一切呼ばず、隔離した一時データディレクトリ（`%TEMP%\AnimaStudioStub-<pid>`）とインプロセススタブワーカー（合成 PNG 生成・通知オフ・サンプルキャラ一覧付き）で GUI を起動できる。`Microsoft.UI.Reactor.Devtools` も有効化されるため、`mur devtools` CLI からツリー確認・操作・スクリーンショット・ログ取得を行える。

```powershell
dotnet build Studio.Stub.cs
dotnet run --file Studio.Stub.cs -- --devtools run
```

主な環境変数（任意）：
- `ANIMA_STUB_ENQUEUE_MS`（既定 `300`）：受付（`onCall`）までの遅延ミリ秒
- `ANIMA_STUB_GENERATE_MS`（既定 `2500`）：画像生成完了までの遅延ミリ秒
- `ANIMA_STUB_CHARACTERS`（既定 `25`）：自動生成するサンプルキャラ数
- `ANIMA_STUB_ROOT`：一時データディレクトリの保存先を上書き（指定時は終了時に自動削除しない）
- `ANIMA_STUB_SCROLL_POPUP=1`：`Character` コンボボックスを開いた直後にポップアップを自動スクロールしてリセット有無をデバッグログへ記録する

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

### モデルとプリセットの追加・切替

既存の Modal App も、**この版のクライアントを使う前に `server.py` を再デプロイ**する。旧サーバーでは新しいモデル指定を受け取れない。
従来の Anima Aesthetic 1.1 だけを使う場合は、モデルの再準備も設定の追加も不要。

1. 追加するモデルの利用条件を確認し、既存の Qwen 3 0.6B テキストエンコーダーと Qwen Image VAE に対応する Anima 系の拡散モデル単体を用意する。
2. 次の例のように使用先と同じ環境の Volume `anima-weights` の `split_files/diffusion_models/` 直下に手動で配置する。
   `prepare` は追加モデルを取得しない。配置・差し替え後は既存コンテナのマウントやモデルキャッシュを更新するため、連続生成を止めて再デプロイする。

```powershell
.venv\Scripts\modal volume put --env main anima-weights .\anima-gem-v3.safetensors /split_files/diffusion_models/
.venv\Scripts\modal deploy --env main server.py
```

3. `models.example.json` を `%LOCALAPPDATA%\AnimaStudio\models.json` にコピーして編集し、アプリを再起動する。
   サンプルの追加モデルのファイル名と各値は記述例。配置した名前に合わせ、使わないモデルは削除する。
   JSON だけの変更なら再ビルド・再デプロイ不要。起動時のみ読み込み、画面からは書き戻さない。

`models` 配列の各要素に `name`（一意の表示名）、`unetName`（例：`anima-gem-v3.safetensors`。パスを含めず大文字・小文字も配置先と合わせる）、
`presets`（1件以上）を指定する。各プリセットの `name` はモデル内で一意にし、以下の値を設定する。

| キー | 値 |
| --- | --- |
| `sampler` | `euler_ancestral`、`euler`、`dpmpp_2m`、`er_sde` |
| `scheduler` | `simple`（省略時）、`sgm_uniform`、`karras`、`exponential`、`normal`、`beta`、`ddim_uniform` |
| `steps` | 1〜100 の整数 |
| `cfg` | 0〜100 |
| `shift` | 0 より大きく 100 以下。省略時は固定版 ComfyUI の Anima 既定値 `3`。`ModelSamplingAuraFlow` で適用 |

起動時は先頭の **Model**、モデル切替時はその先頭の **Preset** を選択する。プリセットが `generation.json` の Sampler・Steps・CFG より優先される。
選択後も5項目を個別に編集できる。モデル・プリセットを切り替えると5項目だけが選択先の値になり、正負のプロンプト、キャラ・倍率、サイズ、Seed、Keep warm 等は維持される。
モデル切替後の初回は重みの読み込みに時間がかかる場合がある。VRAM 管理は ComfyUI に任せる。未配置モデルでの生成失敗時は別モデルで再試行しない。

`models.json` がない・空・有効なモデルがない場合は Anima Aesthetic 1.1 と互換プリセット `generation.json`（従来の Sampler・Steps・CFG、Scheduler `simple`、Shift `3`）を使用する。
不正な項目は Diagnostics とログに記録して除外し、他の有効な項目は利用できる。JSON 自体が読めない場合はエラーを記録して互換設定で起動する。

### 起動と保存

`dotnet run --file Studio.cs` で起動。任意で `generation.example.json` を
`%LOCALAPPDATA%\AnimaStudio\generation.json` にコピー（親フォルダーがなければ作成）すると起動時に読み込む。
正プロンプトは必須。任意で `characters.example.json` を `%LOCALAPPDATA%\AnimaStudio\characters.json` にコピーして編集すると、
起動時にキャラ一覧を読み込んで **Character** コンボボックスに表示する（個人用リストは `.gitignore` 対象のローカル専用ファイルに置く）。
JSON 形式は `{"characters":[{"name":"表示名","tag":"タグ"}]}`。ComfyUI 標準の `CLIPTextEncode` は `()` を強調構文として解釈するため、
タグ自体に含まれる括弧は JSON 上で `\\(` / `\\)` のようにエスケープ済みで記述する（例：`"sample_character \\(series\\)"`）。
**Character** で 1 キャラを選ぶと、クライアント側で `{tag}, {prompt}` の形式で Positive プロンプトの先頭に合成して送信する
（`server.py` の変更や再デプロイは不要）。**Character weight** は `1`（既定、`1.0` 等の等価表現を含む）なら強調括弧無し、
`0` より大きく `10` 以下（小数点はピリオド）の `1` 以外の値なら `({tag}:{weight})` として先頭合成する。
`(None)` 選択時は倍率欄を無効化・`1` へリセットし、入力した Positive プロンプトのみをそのまま送信する。
キャラ選択の有無にかかわらず、Positive プロンプト欄は必須。
キャラ設定も起動時のみ読み込み画面からは書き戻さないため、編集後は再起動で反映する（再ビルド不要）。
`characters.json` が未配置・空の場合は `(None)` のみで起動し、形式不正時はエラーを `Diagnostics` とログに記録したうえで
`(None)` にフォールバックし、キャラ未選択での通常生成は継続できる。
幅・高さは64〜2048の8の倍数、Steps は1〜100、CFG は0〜100（小数点はピリオド）。
Seed は -1 で毎回ランダム、固定するなら表示された非負整数を入力する。
互換プリセットの **Sampler** は `generation.json` の `"sampler": "euler_ancestral"` で設定でき、未指定なら `euler_ancestral`。
画面での変更はその起動中だけ有効で、設定ファイルは書き換えない。設定ファイルを編集した場合は再起動する。

**GPU** は Default（デプロイ時の設定）、L4、A10、L40S、A100-40GB、A100-80GB、H100 から選ぶ。
選択は `%LOCALAPPDATA%\AnimaStudio\gpu.txt` に保存し、次の **Start** で適用する（実行中のコンテナ構成変更による二重起動を防ぐため、連続生成中はロック）。
Default 以外は [Cls.with_options](https://modal.com/docs/reference/modal.Cls#with_options) で指定するため、GPU 変更だけなら再デプロイ不要。
容量は VRAM、金額は [Modal 料金表](https://modal.com/pricing) の GPU 単体の概算米ドル時給（2026-12-23 確認、固定表示）。CPU・メモリ等は別料金。
表示・診断の GPU は要求値であり実際の割り当て結果ではない。

**Keep warm [sec]** は連続生成終了後の待機時間の目安を整数秒（2〜3600）で指定する。
`generation.json` の `"keepWarmSeconds": 15` が初期値（省略時も15秒。サーバー既定 `scaledown_window=15` と一致）。
連続生成開始時に GPU と一緒に `scaledown_window` へ反映し、再デプロイは不要（連続生成中はロック）。
連続生成終了後の推定残り秒数を表示し、次の **Start** でリセットする。
通信時間や Modal の縮退判断により実際の解放時刻とはずれる。待機中も GPU 等の料金が発生し、
設定を変えると別構成になり前のコンテナが残る場合がある。

**Notify when in background** は全ウィンドウ（メインおよびプレビュー）が背面・最小化中のときに、
連続生成の終了（1枚以上生成済み）または失敗停止を1回だけ Windows 通知で知らせる（毎枚の通知は抑止）。
手動キャンセル時は通知しない。クリックで起動中のメインウィンドウを復元・アクティブ化する。
**Include image preview** がオンなら完了通知に最新画像の縮小プレビューを付ける。プロンプトは含めない。
縮小画像は `%LOCALAPPDATA%\AnimaStudio\notification-*.png` に一時保存し、次の開始時と通常終了時に
通知とともに削除を試みる。異常終了時には残る場合がある。画面共有中などはプレビューをオフにする。
両項目は `settings.json` の `notifyOnCompletion` と `includePreview` で初期値を指定できる（既定は両方 true）。
待機秒数と通知の画面での変更は設定ファイルに書き戻さない。
管理者権限での起動や Windows の通知設定により通知が表示されない場合がある。

### 連続生成・適用・上限時間タイマー・停止

- **Start**: ドラフト設定・GPU・Keep warm・上限時間を検証し、1枚完了ごとに自動で次を投入する連続生成を開始する（Seed が `-1` の場合は毎枚再抽選）。
  連続生成中は常駐ワーカー（`bridge.py --worker`）で `Cls.from_name` / `hydrate()` / `with_options()` をキャッシュ再利用し、サーバー側の ComfyUI ポーリング間隔も短縮して（起動待機 0.2秒・履歴待機 0.1秒）生成間の待機ロスを抑える。
  エラー発生時は自動再送せずその場で連続投入を停止する（生成済み画像一覧と開いているプレビューは保持）。
- **ドラフト編集と Apply to Next**: 連続生成中も Model・Preset・Character・Character weight・プロンプト・Negative prompt・Width/Height・Steps・CFG・Seed・Sampler・Scheduler・Shift は編集できる。
  編集途中の内容は送信されず、**Apply to Next** を押して検証が通った時点から次の画像生成開始に反映される（実行中の1枚は中断しない）。
  適用失敗時はエラーを表示し、直前の有効設定と連続生成を維持する。ボタン下に未適用編集の有無と次回使用設定の要約を表示する。
- **上限時間タイマー（Time limit [min or MM:SS]）**: 整数分（1〜120、既定 `5` = `05:00`）または `MM:SS`（`00:10`〜`120:00`）を1つの入力欄で指定する。上限枚数や概算コスト表示は設けない。
  - **Reset Timer**: カウントダウン途中（実行中かつ残り時間 > 0 かつ停止確定前）のみ有効で、生成を止めずに入力値から最大時間へ戻す。
  - 残り時間が `00:00` に到達すると停止が確定し、**Reset Timer** は無効化される。実行中の1枚を完了・追加してから次を投入せず自動停止する。
- **2段階停止**:
  - **Stop after current**: タイマー `00:00` 到達と同様に、実行中の1枚が完了してから次を投入せず停止する。
  - **Cancel now**: 連続ループを止め、進行中の Modal 呼び出しへ帯域外のキャンセルを送る。
  - **Terminate container on cancel**: オフ（既定）なら `pending.cancel()`（`terminate_containers=False`）でコンテナを Keep warm 維持したまま入力のみ停止し、オンなら `pending.cancel(terminate_containers=True)` でコンテナ終了も要求する。
  停止未確認や失敗の場合は、再送前に必ず Dashboard で対象の終了を確認する。自動再送はしない。

### サムネイル一覧・別ウィンドウプレビュー・保存

- 生成画像は `%LOCALAPPDATA%\AnimaStudio\sessions\<session-id>\<連番>-<requestId>.png`（リポジトリ外）に一時保存し、メイン画面右ペイン（幅880px未満では下段）の一覧には縮小サムネイル（`DecodePixelWidth=240`）のみ保持する。
- 一覧のサムネイルまたは **Open Preview** をクリックすると、画像ごとにモードレスの別ウィンドウが開く（同じ画像を再選択すると既存ウィンドウを復元・前面化）。複数画像を並べて見比べられる。
- フル解像度画像は開いているプレビューウィンドウ分だけ一時ファイルから読み込み、ウィンドウを閉じると解放する。
- **Save PNG As…** は各プレビューウィンドウ内に配置し、メイン画面の連続生成中でも実行できる（保存ダイアログの親は各プレビューウィンドウ自身）。
  保存する PNG には `Title`、`Description`、`Software`、`Source`（モデル表示名）、`Generation time`、JSON 形式の `Comment` をクライアント側で埋め込む。
  `Comment` は `model`（表示名）/ `unet_name`（ファイル名）/ `preset`（編集元のプリセット名）/ `prompt` / `uc` / `steps` / `width` / `height` / `scale`（CFG）/ `seed` / `sampler` / `scheduler` / `shift`。
  保存時の画面やプリセット既定値ではなく、各画像の送信時に確定した実値（個別編集、キャラ合成、ランダム Seed の抽選後）を記録する。
  純粋な ASCII は `tEXt` チャンク、非 ASCII を含む場合は文字化けを防ぐため非圧縮 UTF-8 の `iTXt` チャンクとして書き出す。一時ファイルと通知プレビューには含めない。
- セッション一時フォルダーは `.lock` ファイルで保護し、メインウィンドウ通常終了時に削除する。異常終了で残ったロック解除済みフォルダーは次回起動時に掃除する。

**Load Prompt from PNG…**（プロンプト・パラメータ欄の下）から PNG ファイルを選ぶと、
メタデータ内の正プロンプト（`Comment` の `prompt` / NovelAI V4 以降の `v4_prompt.caption.base_caption` と `char_captions`、なければ `Description`）を
**Prompt** 欄へ読み込む。Negative prompt や他のパラメータ・キャラ選択は変更しない。
連続生成中はドラフトのみ更新するため、反映する場合は **Apply to Next** を押す。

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
