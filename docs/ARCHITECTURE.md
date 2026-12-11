# Architecture

## Solution

| Project | Lang | Role |
|---------|------|------|
| `DlsiteClient.App` | F# | Avalonia.FuncUI Elmish UI |
| `DlsiteClient.Core` | C# | API, DB, queue, extract, launcher |
| `DlsiteClient.Platform` | C# | Abstractions |
| `DlsiteClient.Platform.Windows` | C# | Creds, Nest import, protocol (`dlsite-client://play/{workno}`), soft JP locale env, startup |
| `DlsiteClient.Platform.Linux` | C# | XDG paths, libsecret/`secret-tool`, `.desktop` protocol/autostart, Proton/Wine launch, `xdg-open` |
| `DlsiteClient.Platform.MacOS` | C# | macOS Library paths, Keychain (`security -i`), LaunchAgent autostart, `.app`/Wine launch, `open`, macOS Steam |

## Data flow

```
UI (FuncUI) → Core services → Platform traits
Auth → Avalonia WebAuthenticationBroker OIDC (`dlsite.user` / fragment `/home/login`) → POST nest/login → CredentialStore
Library ← GET purchases (+ detail / product.json enrich)
Queue → Range download → cache → 7z extract → library folder
```

## Local state

SQLite under app data: purchases cache, fav/hide, install paths, exe choice, queue order, update_date.

Settings changes publish in memory immediately. A single background writer applies each queued mutation to the last committed state and saves it through a separate SQLite connection. Memory replays pending mutations over the committed state after each write. Shutdown drains pending settings writes.

## Secrets

`__DLsite_SID` / tokens in OS credential store only.

## Session expiry

Nest 401/403 (or `meta.code` 401/403) → `NestSessionExpiredException` → clear credential store + in-memory SID → pause download pump until re-login → UI banner.

## Download / extract isolation

- Background workers + channels; UI observes events only
- External `7z` process for extract/test
- Bounded concurrency via runtime-resizable gates; settings change updates download/extract slots + proxy without restart
- Extract fail → `7z t`; corrupt/incomplete → re-download confirm; test OK → retry extract (skip re-download when cache present)
- Job failures do not kill process

## UI thread / IO

- **Never** block the Avalonia UI thread on network, disk walk, credential vault, or SQLite-heavy sync (no `.GetResult()` / `.Wait()` / sync HTTP from views)
- Use `DlsiteClient.App.UiAsync` to run work off-UI and marshal results back with `Dispatcher.UIThread.Post`
- Thumbnails: async cache + placeholder/skeleton; notify UI when a bitmap arrives
- Library list is paged; do not materialize thousands of row visuals at once

## Logging

Microsoft.Extensions.Logging (minimum level `Trace`) backed by a single Serilog `LoggingLevelSwitch` and thread-safe swappable file sink with fixed rotation (`20 MiB`, 14 files); user sets level + directory only, and runtime changes take effect immediately for all existing `ILogger<T>` instances while flushing and closing the previous file sink.

## Platform compilation

The app target `net11.0-windows` defines `WINDOWS` and references `DlsiteClient.Platform.Windows` exclusively. The neutral `net11.0` target serves both Linux and macOS (zero Apple workloads required on Windows/Linux hosts), referencing `DlsiteClient.Platform.Linux` and `DlsiteClient.Platform.MacOS` and dispatching at runtime via `OperatingSystem.IsMacOS()` in `Services.fs`. `NestImportPrompt.fs` and `DlsiteClient.Platform.Windows` remain strictly compiled into `net11.0-windows` only.

## Metadata and launch state

LibraryService bounds missing-tag fetches to four behind a semaphore, deduplicates in-flight work and caches successful/failed attempts and writes only tags_json through a separate SQLite connection. JSON genres precede product-page genre links. Library and detail subscribe to metadata changes. The tag filter starts background library backfill; the detail page requests its own missing tags.

LauncherService owns Preparing / Starting / Running / Failed state and emits Changed. Process checks run off the UI thread. An executable-path file lease excludes another instance until process exit or start timeout. IGameProcesses supports isolated tests; the real implementation checks process names and module paths, or Wine argv paths. The UI shows a Simple-themed indeterminate ProgressBar while preparing/starting.

## Local CI runners

GitHub Actions runs exclusively on the self-hosted `ai-infra` runners: Windows workstation (`dlsite-build`), XPS 15 Linux host (`xps`, rootless Podman Ubuntu 24.04 container `localhost/ci-dlsite-ubuntu2404:latest`), and MacBook Pro (`mbp`, ARM64 macOS test + `.dmg` packaging runner). `verify-version` validates manifest/tag SemVer parity on XPS before platform jobs start. Tag releases (`refs/tags/v*`) run on `dlsite-build` only after `verify-version`, `windows`, `linux`, and `macos` succeed, emitting versioned Windows MSI, Linux AppImage, and macOS Apple Silicon DMG binaries plus a UTF-8 no-BOM LF `SHA256SUMS.txt`.

Tag queries reuse an in-memory per-work parsed set keyed by the current tags JSON. The library view coalesces service notifications on a 100 ms dispatcher timer and limits tag-choice controls to batches of 60; searching still covers all cached tags.

## Wabi-sabi presentation

Avalonia Simple supplies control templates. App.fs maps the semantic Palette.fs colors to shared brushes and Simple theme resource keys; WabiSabi.fs defines Avalonia styles through typed F# selectors and properties, installed alongside the existing FuncUI views. Work rows/cards remain keyed by Workno, expose accessible names, and accept keyboard activation. Detail tags have their own bounded scroll area. No AXAML resources or Material dependency remain.

## Backup management and save export

`SaveDataRules` centralizes save-directory and save-file classification for both `InstallStaging` update preservation and `SaveExportService`. `InstallStaging` writes AOT-serialized `.meta.json` beside `.origin.txt` when creating update or pre-restore safety backups. `BackupManagerService` scans `.dlsite-client/backups` without following reparse points, shares the per-destination cross-process lease with LauncherService and DownloadQueueService, recomputes prune retention after locking, restores through verified no-follow source handles into a fresh `InstallStaging` commit, and stages deletions through `.dlsite-client/trash`. `SaveExportService` writes atomic folder snapshots and dependency-free Ludusavi `customGames` YAML fragments. `DetailView` (collapsed per-work card) and `SettingsView` (library backup storage card) run all scans and operations off the UI thread through `UiAsync`.

## Multi-account catalog and local import

`AuthSession` coordinates linked accounts persisted in SQLite (`accounts` table) with per-account session secrets stored exclusively in `ICredentialStore` (`session_id:{account_id}`), tracking monotonic in-memory credential generations to fence late expiry callbacks. `DlsiteApiClient` accepts per-call `sessionIdOverride` tokens so multi-account purchase sync and downloads never share mutable session state. `LibraryDatabase` stores `work_accounts` ownership and `works.source_kind` (`nest` or `local`), loading `AccountIds` alongside `CollectionIds` in `ReadLibrarySnapshot`. `DownloadQueueService` resolves an authenticated owning account per work and rejects unmanaged local works without Nest owners. `LocalImportService` scans user-picked folders for ASCII `RJ`/`BJ`/`VJ` work IDs (skipping `.dlsite-client` and reparse points), hydrates new works from public `product.json` with bounded concurrency and offline fallback, and links missing install paths for existing catalog works without overwriting Nest ownership or personal metadata.

## Changelogs, mod-conflict preflight, gamepad navigation & app updates

`RevisionHistoryService` fetches work update changelogs lazily via `DlsiteApiClient.GetWorkRevisionsAsync` with per-session single-flight caching, bounded response reads, defensive JSON/HTML parsing, and soft-fail semantics that never invalidate auth sessions. `ModArtifactDetector` scans candidate install directories (ancestor link-checked, bounded depth/entry cap) for known mod/translation/patch artifacts; `UpdatePreflight.fs` routes every UI update action through one off-UI scan and single modal confirmation when potential conflicts or incomplete scans exist. `GamepadNavigation.fs` enables Avalonia `XYFocus`, focus scroll tracking, modal focus capture/restore, non-conflicting keyboard/Steam-Input navigation shortcuts, and optional active-window-gated native `IGamepadSource` (`WindowsGamepadSource` / `LinuxGamepadSource`) polling translated via `GamepadActionTranslator`. `AppUpdateService` checks GitHub Releases passively over a dedicated cookie-free `"github-updates"` HTTP client with strict SemVer comparison and release-URL origin validation, surfaced via Settings and a version-dismissible `MainView` banner.
