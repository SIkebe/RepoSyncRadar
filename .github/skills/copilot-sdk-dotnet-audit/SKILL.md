---
name: copilot-sdk-dotnet-audit
description: 'Upgrade RepoSyncRadar to a newer Microsoft.Copilot.SDK version or audit a related .NET preview update in the same PR. USE FOR: Copilot SDK update/upgrade, beta upgrade, Microsoft.Copilot.SDK (旧 GitHub.Copilot.SDK) 2.x/beta.N に更新, bundled Copilot runtime refresh, .NET preview release-note audit, SDK source/package diff review, API breaking-change対応, beta/.NET preview変更点をアプリに活かす, PR作成まで. Reads user-provided official URLs plus linked area release notes, updates package/version notices, reads NuGet metadata plus SDK source/tests, applies safe app improvements, validates build/tests, and opens or updates a PR.'
argument-hint: 'target SDK/.NET version or official URL, e.g. 1.0.0-beta.9 / .NET 11 Preview 5 blog; optional: PR作成 / 調査のみ / 特定領域 usage/auth/telemetry/tools'
---

# Copilot SDK and .NET Update Audit

## 役割

RepoSyncRadar の `Microsoft.Copilot.SDK` を新しい version へ安全にアップデートする。単なる package bump で終えず、NuGet package metadata、generated props/targets、XML docs、SDK source/tests、アプリ側 SDK 利用を突き合わせ、必要な breaking-change 対応と beta 変更点の有効活用を小さく実装する。最後に build/test を通し、ユーザーが求めた場合は PR まで作る。

## いつ使うか

- 「`Microsoft.Copilot.SDK` を `1.0.0-beta.N` にアップデートして」と言われたとき
- 「Copilot SDK beta upgrade」「SDK update」「bundled Copilot runtime を更新」などの依頼
- SDK upgrade 後に app integration、usage billing、auth、telemetry、lifecycle、tools/permissions、structured output を見直すとき
- Copilot SDK audit の追加 context として .NET preview ブログや release notes が渡され、SDK / ASP.NET Core / EF Core / WPF / libraries / runtime / C# の変更を RepoSyncRadar に反映できるか確認するとき
- beta 間の変更点を RepoSyncRadar に活かせるか調査し、良い小修正を入れるとき
- Copilot SDK 更新 PR を作成・更新するとき

## 絶対ルール

1. **ユーザー提供の公式 URL を最初に読む**。ブログ記事、release note、issue、PR、docs URL が渡されたら本文だけでなく、本文からリンクされる詳細 release notes / breaking changes / SDK docs も先に開き、関連項目をチェックリスト化してから package audit に進む。概要記事だけ読んだ扱いにしない。通常の fetch が banner、shell、空本文、途中切れだけを返した場合は読了扱いにせず、同じ公式 site の REST API、raw file、release metadata、GitHub API などで本文を取得し直す。RepoSyncRadar の技術スタックに関係する .NET preview では、SDK だけでなく ASP.NET Core/Blazor、EF Core、WPF/.NET desktop、libraries、runtime、C# の area notes も確認する。該当 area note が存在するか分からない場合は release-notes ディレクトリや公式 docs を探し、存在しないことも根拠として残す。
2. **target version を明確にする**。ユーザー指定があればそれを使う。未指定なら NuGet prerelease を含めて候補を確認し、最新へ進めてよいか判断する。
3. **app code と突き合わせる**。SDK の changelog 感想で終えず、`src/RepoSyncRadar.App/Copilot/`、`RepoSyncRadar.Core/Options/`、settings、UI/tests を見る。
4. **public surface 優先**。内部実装だけにあるものは使える API として扱わない。experimental API は `MCPSDK001` 等の警告と変更リスクを明示する。
5. **機密情報を出さない**。トークン、prompt/response content、telemetry content は記録・表示しない。typed in-process `Telemetry` の対応状況は exact package で確認し、対応済みでも privacy-reviewed な用途なしに exporter / `CaptureContent` を追加しない。
6. **既存の未コミット変更を壊さない**。dirty worktree を前提に、関係ない変更は戻さない。
7. **実装は小さく根本に当てる**。package bump、version notice、SDK 契約との不一致、設定の未配線、安全な beta 新機能活用に絞る。
8. **見送りも根拠を残す**。公式 release notes の項目を採用しない場合は、該当コード検索結果と「なぜこのアプリでは不要か」を PR 本文または完了報告に書く。
9. **調査 gate を通るまで編集しない**。target version、公式本文、repository に関係する linked release notes / breaking changes / API docs / issue・PR の evidence matrix を埋める前に package、`global.json`、source を変更しない。
10. **Preview / experimental を理由だけで見送らない**。public に利用可能で、この repository に具体的な価値があり、security・privacy・grounding risk を限定して tests で検証できる機能は積極的に採用する。警告抑制、fallback、撤回条件が必要なら変更と同時に明記する。

## 手順

### 1. 作業範囲と git 状態を確認する

1. `git status --short --branch` で現在の branch と dirty files を確認する。
2. ユーザーが PR 作成まで求めている場合は、必要に応じて作業 branch を作る。既に SDK update PR branch 上ならその branch を使う。
3. 未コミット変更がある場合、関係するファイルだけ読み、ユーザー変更を戻さずに作業する。

### 2. 現在版と target 版を確認する

1. ユーザーが渡した公式 URL をすべて読む。概要ブログの場合は、記事内の release notes / breaking changes / SDK-specific notes / repository に関係する issue・PR へのリンクも辿る。リンク抽出で公式記事の全 area link を拾い、手で見た項目だけに限定しない。本文を取得できない場合は、同じ公式 site の raw/API/release metadata へ切り替える。
2. URL ごとに `source URL / 読んだ本文または diff / repository への relevance / 採用・追随・対象外の判断` を evidence matrix に記録する。リンク先を title や検索 snippet だけで判断せず、少なくとも本文、breaking-change contract、または関連 diff/tests を読む。
3. .NET preview が関係する場合は、公式 release metadata で exact SDK version を確認し、次の area notes を明示的に確認する。存在しない/空の場合もその事実を記録する: SDK、ASP.NET Core/Blazor、EF Core、WPF/.NET desktop、libraries、runtime、C#。RepoSyncRadar では WPF + BlazorWebView + EF Core SQLite + WebView2 + MTP + C# union + release packaging の観点を必ず含め、runtime async、compiler、build semantics、test tooling の主要 issue・PR も追う。公開版は `release.json` の `release.sdk.version` と download notes で確定する。`build-metadata.json` や area note の API 検証版は出荷版より古い場合がある。WPF BlazorWebView の独立した package version も NuGet metadata で確認する。Microsoft Learn のまとめが対象 Preview より古い場合は、対象 Preview の release notes と linked PR/tests を優先し、docs の更新遅延を evidence matrix に残す。
4. 読んだ公式情報から「採用候補」「破壊的変更」「このリポジトリでは対象外」のチェックリストを作る。例: .NET preview なら各 area note の見出しを、`Directory.Build.props`、`.csproj`、release scripts、GitHub Actions、Blazor components、EF migrations、WPF host、docs と突き合わせる。
5. evidence matrix が埋まり、target と repository への影響が説明できることを確認してから編集へ進む。
6. `Directory.Packages.props` と project references から現在の `Microsoft.Copilot.SDK` version を確認する。
7. `dotnet package search Microsoft.Copilot.SDK --exact-match --prerelease --format json` で target 版の存在を確認する。
8. 変更前後の package metadata を読む。
   - `.nuspec`: version、repository URL/commit、dependencies
   - `build/Microsoft.Copilot.SDK.props`: bundled `CopilotCliVersion`
   - `build/Microsoft.Copilot.SDK.targets`: native runtime download/copy/publish behavior
   - README / XML docs: public API surface
   - Release 本文の runtime dependency と .NET package の `CopilotCliVersion` が異なる場合は、exact package の props と実際の `GetStatusAsync().Version` を根拠にする。XML docs には internal DTO も含まれるため、新 API の採用前に source または reflection で public accessibility を確認する。
9. 公式 repo commit が分かる場合、`artifacts/sdk-audit/copilot-sdk` など ignored 配下に checkout/fetch して source/tests を読む。`.nuspec` の repository が SDK repo ではなく runtime repo を指すことがあるため、commit を SDK release tag と同一視しない。公開 tag がない package は exact package の XML docs / public API と props/targets を前後版で比較し、公開 source で確認できない範囲を明記する。

PowerShell で `rg` が無い環境では `Get-ChildItem -Recurse` と `Select-String` を使う。

承認済み proxy feed の検索結果は公式リリースより遅れる場合があるため、最新 Preview は公式 tag と照合する。代替 source を使う許可が必要な環境では、明示許可なしに CDN fallback を実行しない。一時 restore を使う Windows 環境では package cache の絶対パスを短くする。DLL が存在していても長い参照パスは MSBuild のアセンブリ読み取りで `MSB3106` になる場合がある。

### 3. package bump と機械的追随を行う

最低限、次を更新する。

- `Directory.Packages.props`: `Microsoft.Copilot.SDK` version
- `src/RepoSyncRadar.App/Settings/ThirdPartyNotices.cs`: SDK version
- `.github/copilot-instructions.md`: 常時必要な repo-wide SDK 契約が変わる場合だけ更新する。package / bundled runtime version や release 固有 API は毎回の context を膨らませるため記録しない。
- `MCPSDK001` suppression コメントなど、古い beta 番号を含む説明
- SDK 同梱の `build/Microsoft.Copilot.SDK.targets` が公式 GitHub Release に公開された SHA-256 を検証して native runtime bundle を取得する。`copilot_runtime.dll` と参照アセットがビルド/配布物に含まれることを確認する。旧スタンドアロン CLI zip の取得処理は追加しない。

更新後に `dotnet restore RepoSyncRadar.sln` を実行し、target package を NuGet cache に落とす。

EF Core / .NET SDK preview 追随で migration 生成物が変わる場合は、手編集だけで済ませない。必ず `dotnet-ef` を使い、必要なら一時 migration を `dotnet ef migrations add ...` で生成して差分を確認し、`dotnet ef migrations remove` で戻す。`remove` が直前の一時 migration を正しく消すには、その一時 migration がコンパイル対象に入っている必要があるため、`--no-build` のまま remove しない。preview SDK の analyzer が一時 migration を警告にする場合だけ、中間 build に限って `-p:TreatWarningsAsErrors=false` を使い、最終 build は通常の `-warnaserror` に戻す。

### 4. SDK source/tests の差分を読む

前後 version の repository commit がある場合は commit 間 diff を確認する。
隣接 preview の release body が前版の項目を再掲したり「Internal dependency updates only」と記載しながら公開 API を変更したりする場合があるため、release note の列挙をそのまま差分とみなさず、前版 release body、tag 間 diff、exact package の XML docs で実際の変更を確定する。
NuGet の repository metadata が runtime repository の commit を指す場合は、公開 SDK release tag の snapshot commit と区別して記録する。取得できない runtime source を読んだ扱いにせず、package の public API / targets と公開 snapshot の source / tests を照合する。

重点ファイル:

- `dotnet/src/Session.cs`: `SendAsync`、`SendAndWaitAsync`、event handling、timeout、abort、dispose、tool execution
- `dotnet/src/Client.cs`: `CopilotClientOptions`、create/resume session、model listing、stop/force stop、auth status、mode defaults
- `dotnet/src/Types.cs`: `CreateSessionOptions`、`MessageOptions`、`TelemetryConfig`、`SessionHooks`、`InfiniteSessionConfig`、tool/session options
- `dotnet/src/Generated/Rpc.cs` と DTOs: usage/account/quota/auth/model APIs
- `dotnet/src/Generated/SessionEvents.cs` と serializer context: 新規 lifecycle/result/policy events、payload、未知の値と subagent attribution
- E2E/unit tests: session fidelity、streaming、tools、permissions、error resilience、compaction、telemetry、per-session auth、new feature tests

確認した SDK 契約は短くメモする。例:

**生成 API の差分を省略しない**。Client/Session/Types と release note だけで棚卸しを完了しない。前後版の Generated/Rpc、SessionEvents、exact package の XML public surface を比較し、追加 method/DTO/event を採用候補へ入れる。移行が不要でも、新しい管理ポリシー診断や最終モデル結果イベントにはユーザー価値があり得る。公開 source がない版は exact package の public API 比較で補い、未確認部分を明記する。

生成 RPC に既存の SDK 型と同名の public 型が追加されることもあるため、両 namespace を import する箇所は focused build で名前の衝突を確認する。管理ポリシーの schema coverage は欠落・余剰キーの全差分を報告し、型付き DTO に未反映の runtime-only キーも棚卸しする。URL・endpoint の値は一般的な安全文字列 allowlist より先に秘匿する。

- `SendAndWaitAsync` は `AssistantMessageEvent?` を返す。最終テキストは `Data.Content`。
- timeout は idle 待ちの上限で、in-flight agent work の中止ではない。
- `MessageOptions` に JSON schema / response format が無い場合、JSON-only prompt だけを強保証として扱わない。
- Typed structured output が public API にある版では、実際の bundled native runtime と対象モデルで synthetic な schema 送信を検証する。SDK の JSON deserialization は完全な schema validation ではないため、必須フィールドを保存前に確認する。構造化出力を必須とする機能では、未対応モデルのエラーを明示し、送信後の失敗を安易に無形式で再送しない。
- beta.9 以降の tool filter は source-qualified (`custom:*`, `builtin:*`, `mcp:*`) を優先する。

### 5. アプリ側の SDK 利用を棚卸しする

主に以下を見る。

- `src/RepoSyncRadar.App/Copilot/CopilotSessionFactory.cs`
- `src/RepoSyncRadar.App/Copilot/SdkCopilotSession.cs`
- `src/RepoSyncRadar.App/Copilot/SessionConfigBuilder.cs`
- `src/RepoSyncRadar.App/Copilot/RadarPermissionPolicy.cs`
- `src/RepoSyncRadar.App/Copilot/Tools/`
- `src/RepoSyncRadar.App/Copilot/Audit/ToolAuditHook.cs`
- `src/RepoSyncRadar.Core/Options/CopilotOptions.cs`
- `src/RepoSyncRadar.App/appsettings.json`、local settings UI/store
- usage/billing UI と tests

観点:

- response extraction: `ToString()` ではなく `Data.Content` か
- usage: `AssistantUsageEvent` と `Usage.GetMetricsAsync()` の両方を正しく扱っているか。idle 後の metadata 配信と metrics の公開 coverage 契約を確認し、API call ID / event 境界のない累積値に到着時刻ベースで event を加算しない。完全な照合ができない場合は保守的な観測値と過少表示の限界を明記し、遅延 event・取得失敗・重複・50 件の履歴切り詰め・reset を回帰テストする。
- telemetry/logging: option はあるのに SDK に渡していないものがないか
- auth: 明示 token と `GitHub.UseLoggedInUser = false` の意図が守られているか
- lifecycle: dispose/abort/stop の意味を取り違えていないか
- permissions: auto-approve と `skip_permission` の境界が妥当か
- 起動時 `PermissionMode` が public にある版では、必要なモードを create/resume で指定し、`PermissionModeResult` の成功・実効モードを確認する。設定した事実だけで適用済みとしない。Auto recovery は既存の通知付き fallback と別契約であり、active request の再送ではなく同意・capability・最終 outcome を検証する。
- tools: source-qualified tool filtering、`CopilotToolOptions`、ambient tool exposure が安全か
- skills: `Skills.IncludedBuiltinSkills = []` は組み込みスキルだけの除外。スキルを使わない導線では `Skills.Enabled = false` を明示し、ambient / provider-backed スキルも無効化する。
- structured output: SDK に schema support が無いなら防御 parser/tool strategy があるか

### 6. beta 新機能の採用可否を判断する

追加 public API/event ごとに `必須移行 / 自動的な恩恵 / 具体的なアプリ導線・ユーザー価値 / 採用・見送り / 検証方法・撤回条件` の adoption matrix を作る。「必須の API 移行がない」と「新機能に採用価値がない」は別判断にする。現在の固定ツールセットや新規セッション中心の設計だけで価値なしと断定せず、段階的なツール制限、診断、再開導線に活かせるか検討し、必要な設計追加も記録する。

診断を採用する場合は同梱ランタイムで RPC 応答・event 発火を検証する。sessionless policy は SDK 注入の session-local 制限を含まない、キャッシュ応答は live fetch 成功を保証しない、model final-result は内部再試行後のモデル処理単位で課金件数やワークフロー結果ではない、という契約を UI/tests に反映する。explicit app auth を使い、raw account/policy/error 内容を出さず、未報告・未知・subagent・取消・timeout・再利用セッションの遅延イベントを安全に扱う。ネットワークを要する診断は起動時ではなく必要時に行い、検証済みの範囲を超えて成功を主張しない。

`ManagedSettings.ValidateAsync` の成功や `ComposeAsync` の round-trip は、個々の権限パターンの意味的な妥当性や実セッションでの適用を証明しない。新しい権限制限の採用には許可・拒否双方の実動作を検証し、SDK 文書と同梱ランタイムの差があれば記録して適用確認とは区別する。

管理ポリシーの棚卸しを既定モデルだけに限定しない。同梱ランタイムの schema と安全な表示 DTO の対応をテストし、権限・Auto・サンドボックス・MCP/プラグイン等を分類して表示する。未報告・空・false・対象外を区別し、変更可否や取得元を推測しない。交差適用された許可リストは合成結果から消えるため、元の層別リストと交差適用を明示する。機密値は非表示、未知キーは件数のみとし、アプリ注入設定はセッション構築コードと共有して別枠にする。SDK の公開 API に変化がなくても同梱ランタイム（`CopilotCliVersion`）の更新で schema の top-level key が増えることがあるため、更新直後に `Policy_Inventory_Covers_Native_Schema_And_Preserves_Allowlist_Intersection` を実行し、新キーは `CopilotPolicyInventory` の適切なグループ、日英 resx のラベル、値の投影テストへ同時に追加する。

サンドボックスの権限迂回上書きは他の層の root 権限制限にも影響されるため、取得元にそれらの層も含める。`false` を他層やアプリ注入制限の解除と解釈せず、同梱ランタイムの複数層 compose と実セッションの権限確認を区別する。

管理設定に新しい選択軸や旧名の alias が追加された場合は、SDK が返す実効値と metadata を使い、`unmanaged` のような明示的な非管理指定を「欠落」と同一視して旧設定へフォールバックしない。改名されたキーが互換 alias とは限らず、旧キーだけを `ValidateAsync` に渡して警告と正規化後の設定を確認する。`Valid = true` でも未知キーが除去される場合がある。合成後の値が旧設定からの換算かを調べる場合は元の `layers` と比較し、層が未報告なら取得元を推測しない。設定の報告と実行機能への対応も区別し、新旧設定の競合・未報告・未知値の秘匿を同梱ランタイムの compose と表示 DTO の双方で検証する。

結果は重要度順に評価する。

1. **Correctness / user-visible failure**: breaking change、response parsing、timeout/cancel 誤解、tool filter 破綻
2. **Security / privacy**: token fallback、ambient custom instructions、org-level custom agents、prompt/response logging、telemetry content capture
3. **Observability**: SDK logger、runtime log level、request/session IDs、usage metrics、safe lifecycle/error hooks (in-process typed OTel の対応と privacy 境界は exact package で確認)
4. **Lifecycle / reliability**: stop/force stop、idle cleanup、abort on cancel、session persistence/migration
5. **Performance / UX**: streaming/subagent streaming、permission round-trip、model fallback
6. **Preview / experimental opportunity**: structured output、remote sessions、canvas、quota/account APIs、Preview language/runtime/tooling

採用しやすい候補:

- SDK 契約に合わせた code fix
- app settings に存在するが SDK に渡していない option の接続
- `ToolSet().AddCustom(toolName)` など public helper への置換
- 不要な ambient behavior の明示無効化 (`SkipCustomInstructions`, `CustomAgentsLocalOnly`, `CoauthorEnabled`, `ManageScheduleEnabled` など)
- version notice / tests / repo instructions の更新
- Preview / experimental でも、明確な reliability、grounding、observability、performance 改善があり、影響範囲と撤回方法を限定できる機能

慎重に扱う候補:

- OAuth scopes の既定変更。Octokit 側要件と user token strategy を確認してからにする。
- `SystemMessageMode.Replace` への変更。SDK guardrails を落とす可能性があるため、原則 `Append` 維持。
- `skip_permission` の拡大。安全性と auditability を優先する。
- `CopilotClientMode.Empty` の全面採用。`BaseDirectory` / `SessionFs` / `COPILOT_HOME` / keytar / session persistence への影響を別 PR で設計する。
- session deletion / CopilotHome migration。既存 session state を壊す可能性がある。
- experimental cost/quota/account API への依存拡大。ただし nullable/課金 semantics を検証し、既存表示を壊さず段階導入できるなら採用候補に戻す。

Preview / experimental 機能を採用するときは、利用理由、public API status、warning/suppression、失敗時の挙動、focused tests、将来外す条件を変更または PR 本文に残す。

### 7. 実装とテスト

変更した範囲に応じてテストを追加・更新する。

- SDK option wiring: `CopilotSessionFactoryTests`
- Native runtime probes: SDK を直接参照する test host で実行し、現在版の asset-copy targets が動くことを確認する。transitive App reference だけでは旧 native payload がテスト出力に残る場合があるため、managed SDK の版や ping 成功だけを新 RPC/event の対応証明にしない。pending inference の cancellation は待機操作の `OperationCanceledException` で確認する。unwind 中に dispose される別の token callback は実行前に解除される場合がある。Windows の command hook fixture は `timeoutSec` を明示し、送信待ちをそれより長くする。marker 不在時は `hook.end` の error を出し、timeout と設定誤りを区別する。session metadata の host trust grant を永続化された folder trust と混同せず、nullable な MCP policy を実際の server 使用状況と同一視しない。
- config binding/post-configure: `OptionsValidationTests`
- local settings round-trip: `FileLocalAppSettingsStoreTests`
- session config/tool filters: `SessionConfigBuilderTests`
- usage conversion: `CopilotUsageTrackerTests`
- response parsing/fallback: `AdoptionSessionTests`
- tool permission/audit: `RadarPermissionPolicyTests`, `PermissionFlowTests`, `ToolAuditHookTests`

検証は必ず実行する。

```powershell
dotnet build RepoSyncRadar.sln -warnaserror
dotnet test RepoSyncRadar.sln --timeout 10m -- --filter-not-trait Category=Manual
```

Preview 7 の run-level `--timeout` は `global.json` の `test.runner` が `Microsoft.Testing.Platform` の場合にだけ `--` より前へ置ける。未設定の repository では runner opt-in の影響を先に評価し、採用しない場合は timeout を test application 側へ誤って追加しない。

EF Core / migration 生成物を触った場合は、上記に加えて必ず次を実行する。`has-pending-model-changes` が差分ありを返したら、既存 migration designer / snapshot の target model 欠落を疑い、`dotnet-ef` で生成した probe migration の `Up` と designer を読んでから直す。

```powershell
dotnet ef migrations list --project src\RepoSyncRadar.Core\RepoSyncRadar.Core.csproj --startup-project src\RepoSyncRadar.Core\RepoSyncRadar.Core.csproj --context RadarDbContext --no-build
dotnet ef migrations has-pending-model-changes --project src\RepoSyncRadar.Core\RepoSyncRadar.Core.csproj --startup-project src\RepoSyncRadar.Core\RepoSyncRadar.Core.csproj --context RadarDbContext --no-build
```

必要に応じて先に focused test を実行する。失敗したら、今回の SDK update に関係する範囲だけ直す。
ネイティブランタイムを起動する test host には `Microsoft.Copilot.SDK` を直接参照させ、SDK targets をその host でも実行する。ping 成功だけで更新済みと判断せず、`GetStatusAsync().Version` が package props の bundled runtime version と一致することを確認する。
直接参照でも更新されない場合は、出力の `copilot_runtime.dll` と隣接 `runtime.node`、SHA-256 検証済み取得キャッシュの hash を比較する。SDK の未追跡 alias と `SkipUnchangedFiles` は、同じ timestamp / length の別版を古いまま残す場合がある。単に期待 version を古い値へ変えず、repository の version-marker による alias 無効化を確認する。SDK が copy target を wrapper と core dependency に分けた場合、無効化は wrapper の `BeforeTargets` では core 実行後になるため、実際の copy core より前に実行する。

### 8. PR 作成・更新

ユーザーが PR を求めた場合:

1. `.github/pull_request_template.md` を読み、テンプレートに従う。
2. branch を push する。
3. `gh pr create` または既存 PR なら `gh pr edit` で本文を更新する。
4. PR description は英語で書く。
5. Summary には以下を含める。
   - SDK version update
   - bundled Copilot runtime version
   - 読んだ SDK 根拠 (package metadata / source commit / major source/tests)
   - 採用した app improvement
   - source change なしで自動的に享受する runtime、compiler、SDK、test tooling の改善と、この repository で効果がある箇所
   - validation commands

## 完了レポート

最後に日本語で短くまとめる。

- 更新した SDK version と bundled Copilot runtime version
- 読んだ SDK 根拠: package version、repo commit、主要 source/tests、公式 URL evidence matrix
- 見つけた重要 finding 上位 3 件
- 実装した改善と変更ファイル
- source change なしで自動的に享受する改善と、その効果がある repository surface
- 見送った判断事項や future watch
- 検証コマンドと結果
- PR を作った場合は URL、branch、commit

## 参考ファイル

- App SDK adapter: [`src/RepoSyncRadar.App/Copilot/SdkCopilotSession.cs`](../../../src/RepoSyncRadar.App/Copilot/SdkCopilotSession.cs)
- Session factory: [`src/RepoSyncRadar.App/Copilot/CopilotSessionFactory.cs`](../../../src/RepoSyncRadar.App/Copilot/CopilotSessionFactory.cs)
- Session config builder: [`src/RepoSyncRadar.App/Copilot/SessionConfigBuilder.cs`](../../../src/RepoSyncRadar.App/Copilot/SessionConfigBuilder.cs)
- Copilot options: [`src/RepoSyncRadar.Core/Options/CopilotOptions.cs`](../../../src/RepoSyncRadar.Core/Options/CopilotOptions.cs)
- Usage tracker: [`src/RepoSyncRadar.App/Copilot/CopilotUsageTracker.cs`](../../../src/RepoSyncRadar.App/Copilot/CopilotUsageTracker.cs)
