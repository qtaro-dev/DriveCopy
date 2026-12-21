# DriveCopy アーキテクチャ設計書

## 1. 技術選定と採用理由

| 領域 | 採用技術 | 採用理由 |
|---|---|---|
| ランタイム / フレームワーク | .NET 10 (`net10.0-windows`) + WPF | Windows 11 向けネイティブデスクトップアプリとして安定しており、自己完結型 (`win-x64`) 単一/配布フォルダ構成で開発環境なしに実行可能。 |
| UI パターン | MVVM + `ICommand` (`RelayCommand` / `AsyncRelayCommand`) | UI スレッドをブロックせず非同期処理・進捗更新を行い、操作ロジックと表示を明確に分離するため。UI 文言はすべて `.resx` リソース経由で管理する。 |
| 機密情報保護 | Windows DPAPI (`System.Security.Cryptography.ProtectedData`, `DataProtectionScope.CurrentUser`) | OS 標準のユーザー単位暗号化を直接利用でき、パスワードや平文トークンの保存を排除できる。暗号化失敗時はフォールバックせず例外送出で安全停止（Fail-Closed）する。 |
| 永続化 | SQLite (`Microsoft.Data.Sqlite`) | トランザクション対応、プロセス強制終了・再起動後の再開、ジョブ・ファイル状態・ハッシュ・ログの高速検索と整合性保証に適している。 |
| HTTP / ストリーミング | `System.Net.Http.HttpClient` + `IncrementalHash` | 800GB 超の移行を想定しつつ、一時容量上限 20GB でも固定バッファ（80KB）およびチャンク単位（256KB 倍数）で定数メモリのストリーミングダウンロード・アップロード・ハッシュ計算を行える。 |

---

## 2. OAuth 2.0 認証およびスコープ設計

### 2.1 セッション分離とネイティブアプリフロー
- コピー元 (`AccountRole.Source`) とコピー先 (`AccountRole.Destination`) を完全に独立した OAuth 2.0 セッションとして保持・管理する。
- Google ネイティブアプリ向け公式ガイドに従い、システムブラウザ + Authorization Code + PKCE (`S256`) + 暗号学的ランダム `state` 検証 + ローカルループバックリダイレクト (`http://127.0.0.1:{freePort}/callback/`) を使用する。
- アプリ内に架空の OAuth クライアント認証情報を埋め込まず、ユーザー自身が用意した Google Cloud Desktop `client_secret_*.json` の取り込み、または Client ID / Client Secret の明示入力を要求する。API キー (`AIza...` 等) のみの入力は明確に拒否する。

### 2.2 スコープ選定理由
- **コピー元 (`Source`)**: `https://www.googleapis.com/auth/drive.readonly`
  - 任意の既存フォルダ・ファイルの再帰的読み取りとダウンロードのみを許可し、誤変更・誤削除の権限を一切要求しない。
- **コピー先 (`Destination`)**: `https://www.googleapis.com/auth/drive`
  - Google Drive API v3 の仕様上、`drive.file` スコープでは「アプリ自身が作成したファイル・フォルダ」しか参照・一覧・書き込みができず、ユーザーが Drive 上に事前に作成・選択した任意の既存フォルダを参照・一覧表示してツリーを構築することができない。
  - このためコピー先では最小要件として `drive` スコープを採用しつつ、**クライアント実装 (`IGoogleDriveClient` / `GoogleDriveApiClient`) 側で削除 (`DELETE`)・既存ファイル上書き (`PATCH` / `PUT` content)・権限変更 (`permissions`)・サーバーサイドコピー (`files.copy`) の各エンドポイントを実装レベルで完全に排除**し、安全性を担保する。

### 2.3 機密情報の暗号化とログ無害化
- トークンセット（アクセストークン、リフレッシュトークン、有効期限）およびクライアント設定は、`DpapiSecretStore` により `ProtectedData.Protect(..., DataProtectionScope.CurrentUser)` で暗号化し、一時ファイル経由のアトミック置換で保存する。
- 暗号化または復号に失敗した場合は、平文保存やフォールバックを一切行わず `SecretProtectionException` を送出して停止する。
- `SecretRedactor` により、`Bearer` トークン、`access_token`、`refresh_token`、`client_secret`、認可 `code`、`upload_id`、および Resumable Upload セッション URI をログや例外メッセージから自動マスクする。

---

## 3. 一時保存容量の絶対制限・排他予約アーキテクチャ

- 800GB 超のデータを 20GB などの小容量一時領域で安全に処理するため、**全量一括ダウンロードを行わず、ファイル単位で「予約 → ダウンロード → 照合 → Resumable Upload → 再検証 → 永続化 → 一時ファイル削除・解放」** を実行する。
- 容量管理 (`TempQuotaManager`) はバイト単位 (`1 GB = 1,000,000,000 bytes`) で以下を排他ロック下で厳密管理する:
  - `UsedBytes`: アプリ管理下の一時領域内の実在ファイル（部分ダウンロード、失敗残存、前回残存）合計サイズ
  - `ReservedBytes`: 実行中タスクに事前予約された未使用枠
  - 新規予約は `UsedBytes + ReservedBytes + RequestedBytes <= ConfiguredLimitBytes` かつ実ディスク空き容量（安全マージン控除後）以下の場合のみ許可し、二重計上を防ぐ。
  - 書き込み中の想定外サイズ増加や実ディスク空き減少を検知した場合は即座に停止し、設定上限を勝手に引き上げない。
  - 一時ファイルは検証成功および結果の DB 永続化コミット完了後にのみ、当該ジョブが所有するファイルに限定して削除する。

---

## 4. 3 点ベリファイ（完全性検証）アーキテクチャ

通常ファイルはサイズのみでの成功判定を行わず、**コピー元・ローカル一時ファイル・コピー先** の 3 点整合性を確認する:
1. ローカルダウンロード時に `IncrementalHash` により **SHA-256 と MD5 を 1 パス（定数メモリ）で同時計算**する。
2. コピー元メタデータのチェックサム（`sha256Checksum` 優先、未提供時は `md5Checksum` にフォールバックして使用方式を記録）とローカル計算値を照合する。
   - Drive API がハッシュを返さない場合でも、追加の一時ファイルを作成せずコピー元（またはコピー先）ストリームを直接 `IncrementalHash(SHA256)` へ読み直して照合する。
3. 転送前後のコピー元メタデータ (`modifiedTime` / `size` / checksum) を比較し、転送中の変更を検知した場合は成功とせず再評価・保留とする。
4. Resumable Upload 完了レスポンスおよびコピー先再取得メタデータのサイズ・チェックサムをローカル計算値と照合し、3 点すべてが一致した場合のみ検証済み (`Verified`) と記録する。

---

## 5. 永続化・再開・重複防止設計

- SQLite (`Microsoft.Data.Sqlite`) によりジョブ、フォルダ階層（元 ID ↔ 先 ID マッピング）、ファイル転送状態、再試行回数、使用ハッシュ方式・値、エラー・保留理由、監査ログをトランザクション管理する。
- Resumable Upload セッション URI 等の機密状態は DPAPI 保護領域に分離して保持し、SQLite 平文列へは保存しない。
- アップロード完了応答が通信切断等で喪失した場合は、コピー先の `appProperties`（ジョブ識別子および元ファイル ID）とサイズ・ハッシュを照合して重複アップロードを防止する。
- 一時障害（`429`、`403 rateLimitExceeded / userRateLimitExceeded`、`5xx`、通信タイムアウト）には `Retry-After` ヘッダ尊重 + 指数バックオフ + ジッター + 上限付き再試行を行い、恒久エラー（`insufficientPermissions`、`storageQuotaExceeded`、`404`、`400`、リフレッシュ失敗後の `401` 等）は即座に停止する。

---

## 6. v1.1.5 3 段階独立並列パイプライン・負荷制御・構造比較設計

- **3 段階有界 `Channel` パイプライン (`TransferEngine`)**:
  - **Stage 1 (Download)**: `EffectiveDownloadParallelism` (`1..10`) 本が `TempQuotaManager.WaitAndReserveAsync` で容量予約後、`HashingWriteStream` で 1 パス DL＆ハッシュ検証し `uploadChannel` へ投入。
  - **Stage 2 (Upload)**: `EffectiveUploadParallelism` (`1..10`) 本が 32 MiB ゼロコピー `StreamSliceHttpContent` で送信し、通信切断等で結果不明時も `QueryUploadSessionAsync` / `appProperties` による事前回復 (`TryRecoverUncertainUploadAsync`) を行ってから `verifyChannel` へ投入。
  - **Stage 3 (Verify)**: `EffectiveVerifyParallelism` (`1..10`) 本が独立して 3 点チェックサム検証（`Md5` 時は 32 桁値、`Sha256`/`StreamSha256` 時は 64 桁値の一貫性を厳格保証）を実行し、SQLite トランザクション永続化成功後にのみ `.tmp` と DPAPI セッションを削除する。
- **適応的負荷制御 (`AdaptiveConcurrencyController`)**:
  - `SharedRateLimitCoordinator` からの 429 / rateLimit 403 / 連続 503 通知を受けて各工程の実効並列上限を半減（最小 `1`）し、バックオフ解除後の連続成功で `+1` ずつ元の設定上限へ自動回復する。
- **SQLite 書込直列化・孤立 `.tmp` 整理**:
  - `SqliteJobRepository` は `_writeLock` (`SemaphoreSlim(1, 1)`) により最大 30 ワーカー並列時の書込競合を防止し、`jobs` / `transfer_logs`（40 列）を自動マイグレーションする。
  - 完了・取消済みジョブ ID (`CompletedVerified` / `Cancelled`) に属する `dc_*.tmp` のみを `TempQuotaManager.CleanupTempFilesForJobIds` で安全整理する。
- **読み取り専用構造比較 (`JobStructureComparisonService` / `ComparisonCsvExporter`)**:
  - 変更系 API を一切呼ばず `ListFilesPageAsync` / `GetFileMetadataAsync` のみでコピー元ジョブと実コピー先階層を `DestinationId` / `appProperties` で突合し、一致・別名・未コピー・不一致・重複（重複ルート含む）・保留・取得失敗を分類して BOM 付き CSV 出力する。
