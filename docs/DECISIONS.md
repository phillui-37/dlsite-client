# Decisions (ADR)

## ADR-001: Stack = Avalonia.FuncUI F# + C# Core + .NET 11 AOT

- **Status:** Accepted
- **2026-11-23 update:** Use the stable .NET 11 SDK for development, CI and publishing. Target `net11.0-windows` for the Windows app and `net11.0` for Linux. Align Microsoft.Extensions, Microsoft.Data.Sqlite and Serilog.Extensions.Logging on 11.0.0, and use Avalonia 12.1.6 with WebView 12.1.2 and FuncUI 2.0.0.
- Dependabot checks NuGet packages and GitHub Actions weekly. Group Avalonia updates so the app and headless tests can be validated together.
- **Why:** Cross-platform UI; Nest affinity in C#; FuncUI avoids XAML AOT pain; competitive with Tauri on RAM for dense lists
- **Versions (2026-10-15):** Avalonia **12.1.4** + FuncUI **2.0.0** + WebView **12.1.1** (MIT) + Material.Avalonia **3.21.0**; Microsoft.Extensions / Sqlite **10.0.13**
- **AOT smoke (2026-10-15):** **PASS** after VS 2026 C++ Desktop tools. Publish with `vcvars64.bat` then `-p:PublishAot=true -r win-x64`. Output: `artifacts/aot-win-x64/`.
- **JSON:** `AppJsonContext` source-gen for settings + Nest DTOs (reflection JSON is disabled under AOT — mode/settings save crashed without it).
- **Fallback:** If linker missing → trimmed self-contained (`PublishAot=false`).

## ADR-002: Linux / Proton (M5)

- **Status:** Accepted (updated M5)
- Windows remains primary ship target; Linux is supported via `DlsiteClient.Platform.Linux`
- **Secrets:** FreeDesktop Secret Service via `secret-tool` when available; otherwise XDG data file mode `0600` (documented degraded fallback)
- **Windows games on Linux:** launch `.exe` through Proton (preferred) or Wine; optional `ProtonPath` in settings
- **Distribution:** AppImage (see `docs/PACKAGING.md`)

## ADR-003: MD is source of truth

- Chat disposable; update docs before code

## ADR-004: No Nest credential import

- Only `libraryDirectory` / `cacheDirectory` with confirmation

## ADR-005: Rating display

- Store rating as text `x/5`; map from API `point` after verify; default `0/5`; no star glyphs; no personal rating UI

## ADR-006: No Viewer / DLsite Play

## ADR-007: Multi-select = Download + Update + Uninstall

## ADR-008: Extract integrity

- On extract fail: `7z t`; corrupt → re-download; test OK → retry extract

## ADR-009: i18n

- ja + zh-TW in `locales/*.json`; no UI literals in code

## ADR-010: Logging

- User: level + path; rotation/retention fixed in app

## ADR-011: No F# sprintf under Native AOT

- **Status:** Accepted (2026-10-15)
- F# `sprintf`/`printf`/`%A` crash AOT via `PrintfImpl` reflection. Use `DlsiteClient.App.Fmt` / `String.Format`.

## ADR-012: Packaging

- Windows: AOT folder + **MSI** (WiX, per-user or all users; UAC only for all users) wizard — `scripts/publish-msi.ps1`
- Linux: **AppImage** (M5) — `scripts/publish-appimage.sh`; see `docs/PACKAGING.md`

## ADR-013: OAuth = Avalonia WebAuthenticationBroker (MIT WebView)

- **Status:** Accepted (M1), corrected 2026-10-15
- Match Nest: `client_id=dlsite.user`, fragment redirect `https://www.dlsite.com/home/login`
- **License:** `Avalonia.Controls.WebView` **≥ 11.4.0 / 12.0.0** is FOSS (MIT). **11.3.x is legacy Accelerate-only** — do not use.
- Package pin: `Avalonia.Controls.WebView` **12.1.1** (aligned with Avalonia 12.1.x).
- API: `WebAuthenticationBroker.AuthenticateAsync` — WebView2 on Windows (`WebAuthenticatorMode.NativeWebDialog`; Nest redirect is not loopback, so Browser mode is out).
- **STA:** mark `Program.main` with `[<STAThread>]` (and `TrySetApartmentState(STA)`). Without it, .NET leaves main as MTA and WebView2 `CreateBuilder` throws `COMException 0x80010106` (`RPC_E_CHANGED_MODE`).
- **UI thread:** call `AuthenticateAsync` without blocking (no `.GetResult()` / `.Wait()` on the UI thread). Blocking opens an empty login window and freezes the app — the broker needs the dispatcher to paint and navigate.
- Manual SID login kept as debug fallback only.

## ADR-014: UI theme = Avalonia Simple with wabi-sabi palette

- **Status:** Accepted (supersedes Material.Avalonia; 2026-11-07)
- Foundation: Avalonia.Themes.Simple 12.1.4. Keep FuncUI and Avalonia 12.1.4.
- Use a centralized semantic palette and app styles: warm paper/stone surfaces, charcoal ink, clay primary actions and moss secondary/status accents. Keep visible hover, pressed, selected, disabled and keyboard-focus states with accessible contrast.
- No remote fonts, generated artwork, fake texture or decorative damage. Retain bundled/system font fallback and the ja/zh-TW locales.

## ADR-015: Japan locale launch = soft env hint

See ADR-029 for per-game compatibility profiles and the independent Locale Emulator toggle.

- **Status:** Accepted (M4)
- Per-work flag sets child `LANG` / `LC_ALL` to `ja_JP.UTF-8`.
- This flag only sets environment hints. On Windows, the optional user-installed LEProc.exe integration has its own setting and per-work toggle (ADR-029).
- Protocol `dlsite-client://play/{workno}`: launch immediately when exe is known; if multi-exe needs a pick, open the work detail picker instead of failing closed.

## ADR-016: UI never blocks on IO

- **Status:** Accepted (post-M4 hotfix)
- Root cause of library freeze after login: sync thumbnail HTTP via `.GetResult()` while building hundreds of rows on the UI thread.
- Rule: all network/disk/credential/sync IO goes through `UiAsync` (or existing background services). Views only bind state and post UI updates.
- Library paging default **20** (options 50/100). Settings apply on change (no Confirm). Filters collapsed until expanded. Work-type labels from Nest API + locale fallback.

## ADR-017: Nest library folder layout

- **Status:** Accepted (2026-10-15), corrected same day
- Nest `libraryDirectory` (e.g. `D:\DLNest`) is the **parent** of content. Observed tree: `{libraryDirectory}/Game/{makerName}/{workName}/` (cache sibling dirs ignored).
- Detect installs under `Game/` and also at the library root (`{maker}/{work}`, `{workno}`) for older / non-Nest trees.
- Match purchase `MakerName` + `WorkName` (case-insensitive on Windows; strip invalid path chars).
- New extracts: if `{libraryDirectory}/Game` exists, write `{Game}/{maker}/{work}`; else `{libraryDirectory}/{maker}/{work}`.
- Stale `IsDownloaded` cleared when no matching folder remains.
- **Local revision:** do not set `LocalUpdateDate = UpdateDate` on detect (that hid Nest updates). Infer from install-folder mtime; `HasUpdate` is remote `update_date` **after** local stamp. Extracts still stamp `UpdateDate` on success.

## ADR-018: Session expiry handling (M6)

- **Status:** Accepted (M6)
- Detect Nest auth failure on authed calls: HTTP **401/403**, or JSON `meta.code` **401/403**.
- Raise `NestSessionExpiredException` → `AuthSession.InvalidateLocalSessionAsync` clears in-memory SID + OS credential store (no Nest DELETE; session already dead).
- `DownloadQueueService` sets an auth-pause gate (skips pump, cancels active downloads); jobs stay **Queued** so they resume after re-login. User-**Paused** jobs stay paused.
- UI shows a re-login banner (`NeedsRelogin`) until OAuth/SID login succeeds.

## ADR-019: Compact library shell

- Keep the warm paper/stone surfaces, charcoal navigation rail, clay primary actions and moss secondary accents defined by ADR-014.
- Keep controls usable at 960px minimum window width (Steam Deck desktop target). Advanced filters start collapsed.
- Let library toolbar controls wrap; retain shared horizontal scrolling between table header and rows.

## ADR-020: Keep installed data during updates

- Extract into staging on the library filesystem. Commit only after successful extraction. Move the old installation to a retained backup before moving staging into place; restore it if the second move fails.
- Copy local files absent from the archive and known save files into staging. Keep all original files in the retained backup, including conflicts. Backups are outside the game directory and are not cache.
- MSI uses the maintained WiX UI library instead of hand-written progress/error dialogs.

## ADR-021: Private Linux login runtime and game isolation

- Bundle WebKitGTK with dependency closure and GTK resources in AppImage. Build on a fixed Linux baseline; retain package provenance and licenses.
- AppRun records the original host environment before adding private runtime paths. Game and desktop-tool processes restore it.
- Use umu-run when installed to provide the Steam runtime for Proton outside Steam. Retain direct Proton and Wine fallback. All paths use stable per-install compatibility data outside the install tree.
- Linux authentication uses Secret Service through a bundled secret-tool. Missing or locked credential service is a login error, not a successful session save.
- umu WINEPREFIX is the compatibility data root, matching direct Proton STEAM_COMPAT_DATA_PATH; Proton creates pfx inside it. Direct modern Proton uses the required installed Steam runtime entry point.
- umu can create pfx as a self symlink. Create a real pfx directory first so both umu and direct Proton retain the standard Steam compatibility layout and metadata.

VM validation found that private Mesa can make GLX context creation succeed while the framebuffer window stays black. On Linux without a DRM render node, select Avalonia X11 software rendering explicitly. Keep normal rendering on hardware with a render node.

Direct Proton runtime launches expose the game directory, compatibility data, Proton tool directory and runtime directory through STEAM_COMPAT_MOUNTS. Preserve existing mount entries. This supports libraries outside the home directory, including removable storage.

## ADR-022: Compile platform integration by target

Use the SDK `WINDOWS` symbol for the Windows-specific target. Include NestImportPrompt.fs and the Windows platform project only in that target. Compile the matching platform service wiring and Nest settings action with F# preprocessor conditions. The neutral app target is the Linux build and references only the Linux platform implementation. Shared HTTP authentication and normal local-library discovery remain cross-platform.

## ADR-023: Tag fallback and game-start tracking

Use the work's store section for public product.json. Parse genres first, then only genre links in product HTML main_genre blocks. This small parser uses bounded regex operations and no new runtime package. Missing, blocked or invalid metadata leaves tags blank. A semaphore serializes requests; successful and empty results are cached for the session. Persist only tags_json so an asynchronous metadata response cannot replace installation state.

Use LauncherService state events for the indeterminate start indicator. Match the selected executable by process name and path, including Wine argv paths. For a direct native launch, also track the returned child process so an interpreter can satisfy process detection for a shebang script. A file lease keyed by executable path prevents another app instance from starting the same target. Retain the lease until process exit or the three-minute detection timeout. Process monitoring uses IGameProcesses for deterministic tests. This does not infer a different executable spawned by a bootstrap launcher, and process detection does not imply window readiness.

## ADR-024: Linux credential-helper early exit

Linux CI exposed an early-exit credential-helper race: writing to closed stdin raised IOException before the helper exit code was handled. Normalize that failure to secret-service-unavailable and terminate the helper. The regression sends a large dummy value to force the closed-pipe path.

## ADR-025: Local CI runtime

The local CI uses the current stable Node 24 actions: checkout 7.0.1, upload-artifact 7.0.2 and download-artifact 8.0.2. Runner 2.338.0 meets their runtime requirements. Upload MSI/AppImage without ZIP compression because these files already contain compressed payloads.

Windows CI explicitly exports `MSBuildSDKsPath` for the SDK selected by `global.json` after verifying that its `Sdks` directory exists. Writing an empty `MSBuildSDKsPath=` to `GITHUB_ENV` cannot unset a host-inherited value; it causes MSBuild SDK resolution to fail with MSB4236, while the inherited Scoop LTS path directs MSBuild to the .NET 10 `Sdks` directory.

## ADR-026: Linux first-run app-data paths

AppImage first-run testing exposed Environment.GetFolderPath(ApplicationData) returning an empty string when XDG_CONFIG_HOME does not exist. Request SpecialFolderOption.DoNotVerify so path resolution precedes directory creation. Test an absent XDG config directory; do not change process working-directory rules for WebKit.

Apply DoNotVerify to LocalApplicationData for LauncherService's shared lease path too. Linux protocol registration may create XDG_DATA_HOME after that service is constructed; it cannot repair an already captured relative path.

## ADR-027: In-app modal confirmation and Settings validation

- **Status:** Accepted (R1)
- `LinuxShell.Confirm` silently returned `false` on SteamOS/Arch systems without `zenity`/`kdialog`, making destructive confirmations (uninstall, corrupt redownload) fail without feedback. Replace `IShell.Confirm` (`MessageBoxW` / `zenity` / `kdialog`) with a single in-app Avalonia modal confirmation dialog (`DlsiteClient.App.Dialogs.confirmAsync`) styled with the WabiSabi palette and awaited asynchronously via `UiAsync` (preserving ADR-016).
- Use Avalonia `TopLevel.StorageProvider.OpenFolderPickerAsync` for Settings folder selection (library, cache, log directories) rather than OS-specific shell bindings.
- Keep per-field debouncers across FuncUI re-renders in `SettingsView` and validate concurrency (`1–16` / `1–8`), rate limit (`>= 0`), non-empty folders, and custom proxy URLs before calling `SettingsService.Update`, displaying inline localized errors while retaining the user's raw text.

## ADR-028: Work number search and Japanese collation

- **Status:** Accepted (R2)
- Library search uses the existing case-insensitive fuzzy matching across `WorkName`, `MakerName`, and `Workno` (supporting `RJ`/`BJ`/`VJ` work IDs and partial digits).
- Title and maker sorting use a shared `LibraryService.JapaneseComparer` (`StringComparer.Create(CultureInfo.GetCultureInfo("ja-JP"), ignoreCase: true)`) regardless of UI locale, with deterministic secondary tie-breaking (`WorkName` / `Workno`); other sort columns keep their existing ordering.
- Verified under Windows Native AOT (`PublishAot=true`, `TrimMode=partial`, `InvariantGlobalization=false`) so ICU kana collation works without falling back to ordinal ordering.

## ADR-029: Per-game compatibility and launch profiles

- **Status:** Accepted (R3)
- Migrate launch-profile columns transactionally and update them individually. API upserts preserve local settings.
- Use a shared parser for quoted argument tokens and line-based environment assignments. Pass tokens through ArgumentList and apply user environment overrides last.
- On Linux, restore the AppImage host environment before applying runner settings. Preserve automatic runner priority and support explicit Proton and Wine paths.
- On Windows, LEProc receives the absolute game executable and a Windows-quoted argument tail. Launch tracking and leases remain keyed to the game executable. See ADR-015 for the independent Japan locale hint.

## ADR-030: Binary Steam shortcut registration

Use a dependency-free, bounded binary VDF codec and preserve untouched entries
byte-for-byte. Identify DLsite shortcuts by their play URI and retain existing
AppIDs on update. New AppIDs use Steam's IEEE CRC32 convention. Snapshots are
limited to 16 MiB and parsing permits at most 100,000 fields across the entire
document, including the root map, with the existing nesting limit of 32.
Updates must also fit the byte and field budgets before committing.
Legacy bare play URIs migrate in place to `--steam-launch` options.
Steam launches open a window only for executable selection and keep the process
alive until the launch tracker reports completion.

Platform adapters discover Steam and the persistent client executable. Core selects
the most recently used numeric account and serializes updates with a cross-process
lock stored in the canonical account directory, independent of the process temp
directory. Registration checks that Steam is closed before and after acquiring
the lock, verifies the source snapshot, backs it up, and atomically commits
changed bytes while preserving existing Unix permissions. Files are staged with
Unix mode 0600. Artwork uses raw cached bytes when available and can export a
decoded cover as PNG after raw-byte eviction.

Implement and verify in order: codec and fixture round-trip, isolated service
transactions, then Detail rendering and asynchronous actions under both locales.
Tests override Steam discovery with isolated userdata roots, including an empty
override for the no-account case.

## ADR-031: Durable per-work play history and personal metadata

R5 adds independently migrated work columns and normalized shelf membership in one SQLite schema transaction. Every connection enables foreign keys. Dedicated parameterized writes own personal metadata, while the library publishes works and shelves from one read transaction. Deleting a shelf cascades through membership rows.

The executable lease owner queues the confirmed start UTC for persistence while monitoring for exit. Start writes only advance `last_played_at`. At exit, the monitor captures whole monotonic seconds before waiting for the start write, then increments duration and releases the lease. A returned direct child confirms startup immediately, even if it has already exited. Wrapped launches confirm when the target executable appears. The launch monitor reports persistence failures without retrying an ambiguous increment.

After the main window closes and settings flush, the desktop process keeps lease-owning monitors alive until they finish and commit duration. Other instances respect the same lease. A forceful process kill preserves a confirmed start already committed to SQLite.

Window close uses the same pending-write flush as navigation from Detail or Library. It waits for submitted shelf mutations, including Detail's atomic create-and-assign. A failed write leaves the originating view open with the draft and localized error visible for retry. An assignment to a concurrently deleted shelf is discarded and the shelf snapshot is refreshed before navigation continues.

Round 1 Windows verification passed 12/12 lint and SDK contracts, 257/257 regression checks (49 R5), and 306/306 headless UI checks (52 R5). Both managed Release app targets, `net11.0-windows` and `net11.0`, built with zero errors using `PublishAot=false`. See [R5 milestones](MILESTONES.md#r5-playtime-tracking-last-played-status--personal-notes) for the build environment.

## ADR-032: Smart external media opening

- **Status:** Accepted (R6)
- Centralize work-type classification in `LibraryService.ClassifyMedia`; `ICG` is Images and unknown or empty types remain Other. Only Audio, Images, and Videos bypass the game launcher. No embedded viewer or player is introduced (ADR-006).
- `MediaOpenerService` owns media target resolution and external-open errors. It rejects reparse-point install roots and skips reparse points and `.dlsite-client` directories during recursion. Candidates sort by directory depth, then by ordinal-ignore-case relative path with an ordinal tie-breaker. Audio prefers playlists, then tracks. Multiple tracks with a custom player open the install folder when there is no playlist. Images prefer books over individual images. Videos use the first matching file. Empty matches open the install folder.
- Optional per-category application paths are validated as existing fully qualified files, with only directly launchable `.exe` and `.com` binaries accepted on Windows and effective execute access on Linux. Invalid drafts stay in Settings without persistence. An invalid persisted configuration produces `mediaOpen.appInvalid`.
- Configured applications receive the target as one literal `ArgumentList` entry and use their executable directory as their working directory on both platforms. Windows rejects `.cmd` and `.bat` scripts. `OpenPath` uses the OS default handler and requires an existing target. Linux restores the host environment for both default and configured applications (ADR-021).
- Detail and Library share the same asynchronous media opener. Non-game Detail views omit executable selection, launch arguments, compatibility controls, and Add to Steam while retaining metadata and personal collections.
- Settings uses independent revision-guarded queues so typing, picker completion, navigation, locale changes, and shutdown prevent stale saves and picker completions from overwriting newer edits. Sidebar navigation and window close await pending media-app and Locale Emulator writes. Validation errors block leaving until corrected or cleared, and failed SQLite writes keep drafts visible for retry. Each queued mutation persists against the last committed state. The optimistic settings state replays remaining edits after each write, dropping a rejected edit independently.
- Both play protocol entry points dispatch external media before consulting the game launcher. Steam waits for a pending helper and returns 0 on success or 1 with a localized error on failure. Bare protocol launches continue into the desktop while a pending helper runs and log delayed failures.
- Linux default opening observes the helper exit status for up to five seconds. Early nonzero exits report an open failure. A helper still running at the timeout returns an exit-code task that owns its process handle until exit. Detail and Library remain interactive and display a localized error on the UI thread if a delayed failure arrives while the view is active. Configured-app process errors for invalid executables, missing files, or denied access report `mediaOpen.appInvalid`.

## ADR-033: Update backup management and save export

- **Status:** Accepted (R7)
- Extract the save-directory and save-file matching rules from `InstallStaging.PreserveLocalFiles` into `SaveDataRules` so update preservation, save snapshot export, and Ludusavi YAML export share one source of truth.
- Extend `InstallStaging` to optionally write `BackupPath + ".meta.json"` (`BackupMetadata` registered in `AppJsonContext` for Native AOT) alongside `BackupPath + ".origin.txt"`. Existing backups without `.meta.json` remain readable and are verified strictly by exact canonical `.origin.txt` ownership, with an approximate-date flag.
- `BackupManagerService` owns discovery, restore, single-delete, and keep-latest-N prune. Launch monitoring, extraction through DB commit, and backup mutations share a cross-process file lease keyed by canonical destination path under `{AppDataRoot}/work-locks/`. Backup mutations check active download/extract and game launch state, revalidate verified GUID backup paths without following reparse points, and refuse conflicting or unverified entries.
- Restore copies the verified backup into a fresh `InstallStaging` stage and commits through `InstallStaging.Commit`, ensuring live saves win over backup saves, pre-restore files become a new safety backup, rollback restores the live install on failure, and the source backup is never mutated or deleted. DB `LocalUpdateDate` updates to the restored backup's recorded revision (or `null` for legacy backups). `RecoveryPaths.Normalize` canonicalizes Apple's read-only root `/var`, `/tmp`, and `/etc` aliases to `/private/*` on macOS (and `WorkDestinationLease` resolves on-disk casing via `F_GETPATH` on macOS) so destination leases, containment checks, and backup discovery share one identity while preserving case-sensitive volume distinctions and rejecting all other symlinks. `RecoveryTreeCopy` enforces descriptor-pinned, symlink-safe reads on Windows (`CreateFileW` + `GetFinalPathNameByHandleW`), Linux (`open(O_NOFOLLOW)` + `statx` + `/proc/self/fd`), and macOS development hosts (`open`/`openat(O_NOFOLLOW)` + `fdopendir`/`readdir` + `fstat` + `__fcntl(F_GETPATH)`). `ArchiveExtractor.ResolveSevenZip` resolves executable `7zz`/`7z`/`7za` (`faccessat(..., X_OK, AT_EACCESS)`) from verbatim `PATH` entries (plus Homebrew fallbacks on macOS) on both Linux and macOS.
- Deletion moves the validated backup directory into `{recoveryRoot}/trash/{id}` on the same volume before removing sidecars and deleting the trash tree, retrying leftover trash entries on later maintenance without affecting live installs or active backups.
- `SaveExportService` exports matched regular save files (skipping reparse points and `.dlsite-client`) into an atomically renamed folder snapshot (ideal for Syncthing/Rclone incremental sync) and generates dependency-free Ludusavi `customGames` YAML fragments using single-quoted scalars and glob-escaped paths. No third-party YAML library is added.
- UI exposes a collapsed-by-default **Backups & Saves** card in `DetailView` for installed works and a **Backup storage** card in `SettingsView`, keeping all filesystem scans and mutations off the UI thread (`UiAsync`) and confirming destructive or overwriting actions via `Dialogs.confirmAsync`.

## ADR-034: Multi-account catalog merging and unmanaged local folder import

- **Status:** Accepted (R8)
- Add `accounts`, `work_accounts` (`NOT NULL` composite primary key with `ON DELETE CASCADE`), and `works.source_kind` (`'nest' | 'local'`, default `'nest'`) in one transactional SQLite schema migration, plus partial unique indexes enforcing unique non-null `accounts.login_id` and at most one `is_active = 1` row.
- Keep session secrets exclusively in `ICredentialStore` under `session_id:{account_id}` (`AuthSession.CredentialKeyFor(accountId)`). Store credential before committing login state; clear legacy `session_id` / `login_id` keys on active invalidation/logout and gate one-time legacy credential migration with a durable `settings` marker (`r8_legacy_account_migrated`) so removing the last account never re-imports stale legacy credentials.
- Maintain a serialized account mutation gate (`SemaphoreSlim`) and monotonic per-account in-memory credential generation in `AuthSession`. `SettingsAwareProxyHandler` disables automatic cookies (`UseCookies = false`) and `DlsiteApiClient` accepts explicit per-request `sessionIdOverride` tokens so concurrent syncs, downloads, and public lookups never leak or race on cookies. Target re-login validates OIDC `login_id` against the target and existing accounts before touching credentials and rolls back credentials on DB failure. `RestoreAsync` rebuilds sessions from scratch and respects durable `needs_relogin`.
- `LibraryService` syncs one or all authenticated accounts using each account's immutable session snapshot (rejecting non-success `meta.code`, missing purchase arrays, and page-cap truncation), fences `CommitAccountPurchases` under `AuthSession.RunWithSessionFenceAsync` (which also refreshes the in-memory account snapshot for `LastSyncedAtUtc`), and reconciles newly orphaned works in the same transaction. Removing an account or losing a work's last owner retains exclusive works with installs or any user customization (`is_favorite`, `is_hidden`, playtime, status, notes, launch profile, selected exe, shelves) as `source_kind = 'local'` and deletes untouched cloud-only exclusives.
- `DownloadQueueService` resolves an authenticated owning account per `workno` (active owner first, then any other healthy owner; active-session fallback applies only to legacy `nest` rows with zero recorded owners when the active account is healthy), pins the claimed worker's `AccountSessionSnapshot` through download and 401 invalidation, and shares a per-work reservation lock with `LocalImportService` so queued/active downloads cannot be redirected. Unmanaged `local` works without an owning account are rejected from download queueing and report `HasUpdate == false`.
- `LocalImportService` validates the root and all ancestors against reparse points and `.dlsite-client` recovery components before walking depth <= 3 with ASCII-bounded `(?<![A-Za-z0-9])((?:RJ|BJ|VJ)[0-9]{6,8})(?![A-Za-z0-9])` matching, stops descending into matched work directories, deduplicates deterministically (shallowest path then ordinal), revalidates paths under the per-work download reservation lock, and hydrates new works from public `product.json` (`RJ -> maniax/home`, `BJ -> books/maniax`, `VJ -> pro/maniax`, concurrency 4, timeout 15 s) via defensive AOT-safe `JsonDocument` parsing with per-candidate soft-fail fallback. `ReconcileLocalInstallsAsync` preserves an unmanaged local work's recorded `install_path` while offline.
- Unmanaged local works support non-destructive DB-only removal (`RemoveUnmanagedWork`, navigating back only when removed while Detail is still mounted) and on-demand public metadata refresh (`RefreshUnmanagedMetadataAsync`, guarded by `IsUnmanagedLocal` and SQLite ownership predicate). All UI actions (including active-account switching and Sync All result reporting) run off the UI thread (`UiAsync`) and confirm destructive mutations via `Dialogs.confirmAsync`.

## ADR-035: Update changelogs, mod-conflict preflight, gamepad navigation, MSI discoverability & passive GitHub release checks

- **Status:** Accepted (R9)
- **Revision history (`RevisionHistoryService` + `DlsiteApiClient.GetWorkRevisionsAsync`):** Post `workno` to `https://www.dlsite.com/{StoreSection(siteId)}/product/revision/ajax` via `DlsiteApiClient` (`AllowAutoRedirect = false` on POST; `SettingsAwareProxyHandler` strips auth off-origin), never calling `EnsureAuthedStatus` so HTTP 401/403 or geo-blocks soft-fail without clearing user sessions. Read at most 512 KiB before parsing with AOT-safe `JsonDocument` or strict `<dt>/<dd>`/`<tr>/<td>` date-row HTML extraction; reject login/unrelated HTML and distinguish `Found`, `Empty`, and `Unavailable`. Cache per-session single-flight tasks keyed by `(workno, storeSection, locale, sessionKey)` with internal 15 s timeout, per-caller cancellation via `WaitAsync`, and automatic eviction of failed/unavailable fetches.
- **Mod/translation conflict preflight (`ModArtifactDetector` + shared UI `UpdatePreflight`):** Reuse `RecoveryPaths` ancestor and entry link checks (probing via `File.GetAttributes` so access/I/O failures return `ScanIncomplete`), bound traversal to depth `<= 16` (marking depth truncation incomplete) and `<= 20,000` total entries (counting skipped entries), and return `ModScanResult(Matches, ScanIncomplete)`. Route all five UI update triggers (`DetailView` Update, `LibraryView` list/grid/hybrid Update, batch Update, and Update All) through one async preflight helper that snapshots and deduplicates targets, scans off-UI, and shows at most one bounded `Dialogs.confirmWithDetailsAsync` modal only when matches or incomplete scans occur.
- **Gamepad / Steam Deck navigation (`GamepadNav` + `IGamepadSource` + `GamepadActionTranslator`):** Enable Avalonia 12 `XYFocusNavigationModes.Enabled` on `MainWindow` and modal dialogs, add `BringIntoView()` on focus changes, extend `WabiSabi.fs` `:focus-visible` rings to `CheckBox`/`ComboBox`/`TextBox`/`MenuItem`, and restore/recover focus safely after dialog close or page swap (verifying attachment, visibility, and enabled state). Keep Steam Input keyboard shortcuts (`Escape`/`BrowserBack`/`Alt+Left` back, `Ctrl+PageUp`/`Ctrl+PageDown` tab cycle) non-conflicting and respectful of open popups and text editing. Make direct hardware polling (`WindowsGamepadSource` XInput P/Invoke / `LinuxGamepadSource` `/dev/input/js*`) opt-in via `AppSettings.EnableDirectGamepad` (default `false` so Steam Deck Steam Input never double-activates), gated strictly on active top-level/modal window state with neutral-return latching on focus loss or disconnect.
- **App icon & MSI discoverability:** Check in generated Wabi-Sabi `packaging/assets/dlsite-client.ico` (16/32/48/64/256) and `packaging/assets/dlsite-client.png` (256×256). Wire `<ApplicationIcon>` on `net11.0-windows`, `ARPPRODUCTICON`, `ARPURLINFOABOUT`, and `Manufacturer="Phil Lui"` in `packaging/windows/Product.wxs` (`ARPNOMODIFY=1` is inherited from `WixUI_InstallDir` so it must not be duplicated in `Product.wxs`), and copy the real PNG in `scripts/publish-appimage.sh`. Do not add a Start Menu uninstall shortcut next to Launch; Windows Installed Apps and right-click Uninstall handle removal once ARP discoverability is fixed. Keep `scripts/` at 8 files.
- **Passive GitHub Releases update check (`AppUpdateService`):** Register a dedicated named `HttpClient` (`github-updates`) with `SettingsAwareProxyHandler(settings, allowRedirects: false)` so DLsite session cookies never touch GitHub and redirects are bounded strictly to `https://api.github.com/`. Register `GitHubReleaseDto` in `AppJsonContext` (ADR-001). Compare strict SemVer 2.0 against `AppVersion.Current` (from assembly version), ignore drafts/prereleases, validate `html_url` strictly against `https://github.com/phillui-37/dlsite-client/releases/`, persist `AppSettings.CheckAppUpdates` (default `true`), coalesce overlapping passive/manual checks, suppress late passive results after opt-out, and key banner dismissal by version tag.

## ADR-036: macOS (Apple Silicon) platform implementation & DMG release

- **Status:** Accepted
- **Neutral `net11.0` TFM:** Implement `DlsiteClient.Platform.MacOS` on neutral `net11.0` (no `net11.0-macos` Apple workload dependency) and select macOS vs Linux services via `OperatingSystem.IsMacOS()` in `Services.fs`. This keeps Windows, Linux, and macOS building cleanly with the standard `.NET 11` SDK while preserving ADR-022 (excluding `NestImportPrompt.fs` and `DlsiteClient.Platform.Windows` from `net11.0`).
- **Keychain without argv secret exposure:** `MacCredentialStore` invokes `/usr/bin/security -i` over stdin with hex-encoded `-X` payloads (rejecting control/quote characters in account keys) so session tokens never appear in process arguments (`ps`), failing closed with `auth.keychainUnavailable` if Keychain is unavailable. Accepts an optional keychain file path for isolated temporary-keychain tests.
- **Native `.app` + optional Wine/CrossOver/Whisky:** `MacShell` uses `/usr/bin/open` (`-a` for `.app` bundles, direct `ProcessStartInfo` for raw executables) and `LaunchProfileParser.ValidateExternalAppPath` accepts valid `.app` bundles (`Contents/Info.plist`) and executable files (`faccessat` `X_OK`) on macOS. `LauncherService` discovers `.app` bundles (without descending into internal bundle subdirectories), Mach-O/script executables, and `.exe` files; `MacProcessLocale` launches `.app` via `open -W -a` and Windows `.exe` via discovered/configured Wine, CrossOver, or Whisky with isolated per-install prefixes.
- **Standalone `.app` + `.dmg` packaging:** `scripts/publish-macos.sh` builds self-contained single-file `osx-arm64` (`IncludeNativeLibrariesForSelfExtract=false` so `Contents/MacOS/` contains only signed Mach-O binaries — `DlsiteClient.App`, `*.dylib`, and `7zz` — while `locales/`, `dlsite-client.icns`, and `7zip-License.txt` live in `Contents/Resources/`, avoiding macOS `codesign` rejecting unsigned PE `.dll` subcomponents), bundles SHA-256-verified official 7-Zip `26.06` (`7z2606-mac.tar.xz`), generates `dlsite-client.icns` from `packaging/assets/dlsite-client.png` via `sips`/`iconutil`, writes `Info.plist` with `CFBundleURLTypes` (`dlsite-client`), ad-hoc signs bottom-up (`codesign --verify --deep --strict`), and wraps `DlsiteClient-<version>-macos-arm64.dmg` via `hdiutil`. Gatekeeper users open via right-click → Open or `xattr -dr com.apple.quarantine` until Developer ID notarization is configured.
- **Explicit macOS CJK `FontManagerOptions.FontFallbacks`:** On macOS, configure `FontManagerOptions.FontFallbacks` (`Hiragino Sans`, `PingFang TC`, `PingFang SC` for `ja`; `PingFang TC`, `Hiragino Sans`, `PingFang SC` for `zh-TW`) while leaving `DefaultFamilyName` unset, so `FontManager.TryMatchCharacter` resolves each requested weight directly via `SystemFontCollection.TryGetGlyphTypeface` instead of Avalonia 12.2.1's script fallback cache locking onto a SemiBold/Bold face from startup Katakana headings and poisoning subsequent `FontWeight.Normal` Katakana or CJK-punctuation runs.

## ADR-037: Linux system Proton discovery, direct-Proton fallback, and discrete GPU offload

- **Problem:** Real-hardware EndeavourOS testing exposed two Linux launch gaps: (1) system-installed Proton builds such as AUR `proton-ge-bin` (`/usr/share/steam/compatibilitytools.d/proton-ge-bin/proton`) were invisible because discovery only checked user Steam library roots, and `ResolveSteamRuntime` hard-failed with `launcher.steamRuntimeMissing` when `SteamLinuxRuntime` and `umu-run` were absent even though host `GE-Proton` ran cleanly; (2) hybrid-GPU laptops (Intel iGPU + NVIDIA RTX dGPU) launched games on the integrated GPU unless PRIME offload and Vulkan device selection variables were set.
- **Decision:**
  - **Proton discovery & execution priority:** Scan Steam libraries (`STEAM_COMPAT_CLIENT_INSTALL_PATH`, `~/.steam/steam`, `~/.steam/root`, `~/.local/share/Steam`, Flatpak `data/Steam` and `.local/share/Steam`, plus `libraryfolders.vdf`), system compatibility directories (`/usr/share/steam/compatibilitytools.d`, `/usr/local/share/steam/compatibilitytools.d`), and `STEAM_EXTRA_COMPAT_TOOLS_PATHS`, deduplicating by canonical path and sorting Proton builds ahead of Wine. Auto-launch prefers `umu-run` → Proton wrapped in its `toolmanifest.vdf` Steam Linux Runtime `_v2-entry-point` when installed → direct `proton run` on the host (setting `STEAM_COMPAT_CLIENT_INSTALL_PATH` and logging a warning if the runtime manifest appid is absent) → `wine64` / `wine`.
  - **Discrete GPU offload:** Read `/sys/bus/pci/devices` display controllers (`0x0300`, `0x0302`, `0x0380`), ignoring `vfio-pci` passthrough devices, and verify both kernel driver (`nvidia` vs `amdgpu`/`radeon` vs `xe`/`i915`) and userspace Vulkan/GLVND ICD files without spawning subprocesses. When `AppSettings.UseDiscreteGpu` (default `true`) is enabled and a discrete GPU has driver support, inject NVIDIA PRIME offload (`__NV_PRIME_RENDER_OFFLOAD=1`, `__GLX_VENDOR_LIBRARY_NAME=nvidia`, `__VK_LAYER_NV_optimus=NVIDIA_only`, `MESA_VK_DEVICE_SELECT=<vendor>:<device>!`) or Mesa PRIME (`DRI_PRIME=pci-<slot>`, `MESA_VK_DEVICE_SELECT=<vendor>:<device>!`) before per-work `LaunchEnv` overrides.
  - **Distro-aware missing-driver guidance:** When a discrete GPU is detected without working driver support (missing kernel module, `nouveau` fallback, or missing userspace Vulkan/GLVND files), allow launching on the default GPU while surfacing a localized notice with distro-specific installation instructions derived from `/etc/os-release` (`ID` / `ID_LIKE`).
