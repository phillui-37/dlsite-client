# Milestones

| ID | Scope | Status |
|----|--------|--------|
| M0 | Docs SSoT + FuncUI F# / C# Core skeleton + Native AOT smoke gate | done (pushed a549dba) |
| M1 | Auth + purchases sync + Nest path import; probe tags + product.json DLC | done (OIDC WebView2 + Nest path confirm) |
| M2 | Library UI (3 modes, filters, cols, search, detail) + i18n + tags/DLC if proven | done |
| M3 | Download queue, multi-select DL/update, resume, extract triage, rate limit, proxy, isolation | done (Up Next reorder, live slots/proxy, extract triage UX) |
| M4 | Launcher, protocol, locale, settings (log/proxy/rate), fav/hide, multi-select uninstall | done (protocol→picker, change exe, library Play, live log) |
| M4.1 | Library perf/UX: off-UI IO, async thumbs, paging 20/50/100, collapsed filters, live settings | done |
| M5 | Linux + keyring (libsecret) + Proton/Wine launch + **AppImage** packaging | runtime implemented; SteamOS VM checks pass; physical Deck / Gaming Mode checks remain |
| M6 | Session expiry: detect Nest 401/auth fail, clear SID, prompt re-login, pause queue | done |

## LM Studio

Optional for boilerplate only (`localhost:1234`). Auth, download correctness, architecture stay human/agent-owned.

## Functional review and UI refresh — 2026-10-16

- Added a dark navigation rail, compact search and filter controls, flat table headers, and keyboard-focusable navigation and filter buttons.
- Advanced library controls start collapsed. Table headers and rows share horizontal scrolling.
- Grid and hybrid modes now expose the existing Update action.
- Downloads has Resume all for paused and failed jobs. The operation preserves cache, progress, queue order, and auth pause. It persists once and sends one change event.
- Fixed re-queueing a completed work: replace its old completed row before saving to SQLite.
- Removed F# formatted output from the fatal-error path for Native AOT.
- Proton launch now sets a persistent compatibility data directory and the detected Steam client path. Reference: [Valve Proton launcher](https://github.com/ValveSoftware/Proton/blob/master/proton).
- Validation: Release build for both app target frameworks passed. Ten isolated queue checks passed against a temporary SQLite database. Windows Computer Use confirmed library rendering, advanced-filter controls, and the disabled Resume all button for an empty queue. Windows Native AOT publish and window startup also passed; compiler AOT/trim warnings remain. No live download or Linux game launch was tested.

### Follow-up fixes — 2026-10-16

The three listed defects are fixed: staged updates with retained backups and rollback, native Linux executable discovery, and persistent AppImage registration. Tests passed on Windows (27) and SteamOS recovery (27). See [SteamOS validation and remaining blockers](STEAMOS.md).

The MSI now uses standard WiX wizard and maintenance dialogs, bundles 7-Zip, and uses native dual-purpose installation scope without SummaryInformation patches. Per-user install/repair/removal and data retention passed. A 0.1.0 test baseline upgraded to 0.1.1 successfully. A silent all-user install was correctly refused without administrator rights; elevated install/repair/removal still needs an administrator session.

### SteamOS runtime work — 2026-10-17

Bundled private WebKit/GTK/TLS resources and software Mesa for systems without a render node. Game launches restore host environment values. Added Secret Service failure handling, custom/external Proton discovery, umu support and required-runtime resolution for direct Proton. Windows regression checks: 29. SteamOS regression checks: 41. Real GE-Proton, direct Proton and Wine probe launches passed. The actual AppImage passes login, 683-purchase sync, keyring storage, restart restore, logout and re-login. FUSE and extract-and-run pass; see [SteamOS results](STEAMOS.md).

### Platform-only Nest integration — 2026-10-17

Nest import is now compiled only in the Windows app. Linux excludes its UI, first-run module, service field and registration, and no longer references the Windows platform DLL. Both Release targets build. Assembly metadata and dependency manifests confirm the separation; 29 regression checks pass. Existing packaged artifacts predate this source change.

### Batch selection after sorting — 2026-10-17

Reproduced in the actual library view with Avalonia Headless: after update-available sort, clicking synthetic RJ024 also checked RJ025 and RJ013. Unkeyed row controls retained callbacks for previous works; programmatic IsChecked updates fed back through the same selection handler. Rows now have Workno keys in list/grid/hybrid modes, and selection changes only on checkbox Click. Sixteen headless UI checks cover sort, redraw, selection/unselection, mode changes, filtering and paging. Both Release app targets build; 29 core regression checks pass. Run: dotnet run --project tests/DlsiteClient.LibraryUiTests -c Release. Packaged artifacts have not been rebuilt for this source fix.

### Filters, tags, install folder and launch state — 2026-10-17

Added update-available filtering, complete-tag filtering with background metadata loading, detail tag loading and an Open game folder action. Corrected the store-section product.json endpoint; public HTML genre links are the fallback. Blocked metadata remains blank. Tag writes retain install/download state.

Added a circular launch indicator, executable process monitoring, a three-minute start timeout, running-state display and duplicate-start prevention through a shared executable-path file lease. The lease works across application instances. Different executable names started by bootstrap launchers cannot be inferred reliably.

Validation: 48 Windows core checks and 33 headless UI checks pass. Public product JSON and HTML were checked against a live work. Both app targets build. These changes have not been tested with a live commercial game or repackaged into MSI/AppImage.

### Local CI and release builds — 2026-10-17

GitHub Actions now runs on the Windows PC and its local SteamOS VM (Ubuntu 24.04 build userspace). Run 38945000421 passed 48 Windows core checks, 60 Linux core checks, 33 headless UI checks per platform, Native AOT MSI publishing and MSI maintenance checks, AppImage packaging and bundled-runtime checks. CI exposed and fixed an early-exit Linux credential-helper pipe race; its forced large-input regression also passed three local runs. The VM command agent now uses a persistent service, and a full power-off/start check passed. Windows runner startup uses the current account's Startup folder.

The fresh AppImage desktop check found a first-run empty-path defect when XDG directories did not exist. App-data and launch-lease paths now resolve without requiring existing directories. All 62 Linux checks pass. The fixed FUSE package shows library/settings and the native vivion ID login form at 1280 x 800 with a fresh user config root. No new credentials were entered.

### Basic functionality verification and UI handoff — 2026-11-04

Fixed the OAuth callback validation gap: the generated authorize-state is now retained through WebAuthenticationBroker and must match the callback state before the token is exchanged. The callback parser also rejects a callback URI whose scheme, host, port or path differs from the configured redirect. Regression coverage checks matching, mismatched and missing state, and a wrong callback path.

Fresh local validation: Windows `net10.0-windows` Release build passed with `PublishAot=false` (managed dev build); Linux `net10.0` Release build passed. Core regression suite passed 53 checks and headless library UI suite passed 33 checks. Builds report existing compiler/package warnings; no errors. No live account login, purchased work download, or commercial game launch was performed. One auth verification gap remains: `docs/API.md` and ADR-013 specify a different redirect path from `NestOidc` and the architecture flow. The state and callback-origin/path checks are covered locally, but the actual broker redirect must be confirmed against the currently registered Nest flow before claiming end-to-end login verification.

UI handoff for the next design pass (source review; no rendered-screen review in this verification):
- Main shell: fixed 176 px navigation rail, with Library, Downloads and Settings inside the shared content area; session-expiry banner appears above page content.
- Library: many filters, search, mode/sort controls and batch actions share one compact header; list, grid and hybrid modes are already implemented. Revisit hierarchy and density while preserving the working filter, paging and selection behavior.
- Downloads: Active, Up Next and Completed are stacked vertically in one scrolling page; Resume all is in the heading area. Review queue hierarchy and per-row action discoverability.
- Settings: a long single scrolling form. The manual SID fallback is visible in the account section alongside normal login/logout/sync and is a strong candidate to demote or remove from the primary flow.
- Detail: a work information page with launch state, executable choice and folder action. Review information grouping and launch-action prominence.

Keep this pass UI-only; functional state and flows above are verified and should remain intact. Physical Steam Deck/Gaming Mode and live Nest account flows remain unverified in this run.

### Downloads queue UI rework and redirect-literal audit — 2026-11-04

Downloads page rebuilt around three queue cards (Active, Up Next, Completed) with per-section counts and localized empty states; per-state row actions (pause/resume, retry extract after a failed extraction, confirmation-gated redownload for corrupt archives, open library for finished works) and Up Next reorder controls. `Resume all` stays in the page heading and enables only while a paused or failed job exists; the heading keeps session speed/max/total and the auth-pause banner. All job status text now resolves through `locales/*.json`: added `downloads.state.downloading|paused|failed|completed` (ja, zh-TW) next to the existing extracting/queued keys, removing the last raw enum-name fallbacks in the row status line. Missing keys already referenced by the shipped Library, Detail and Settings views (`library.col.downloaded.yes`, `detail.info`, `detail.launchSettings`, `settings.language.ja`, `settings.language.zh-TW`) were filled in both locales.

Headless UI coverage for DownloadsView: 21 new checks seed persisted jobs (two paused, completed, failed, corrupt-archive) into the isolated database, rebuild the queue service from it, and hold the auth pause so the pump starts no download. They assert section grouping and counts, localized paused/corrupt status labels, per-state action visibility, per-row resume, persisted move-up reorder, resume-all semantics plus its disabled state, the confirmation gate on redownload, clear-completed persistence and empty states. Suite total is now 54 checks (33 prior + 21 new); core regression remains 53 checks. Windows solution Release build with `PublishAot=false` (both TFMs) passes with the usual pre-existing warnings; the Linux target was cross-compiled from Windows this pass, not re-run in a VM.

Redirect-literal audit of the auth gap noted above: the earlier "identical strings" comparison was vacuous — it compared `NestOidc.RedirectPath` with `RedirectUri.AbsolutePath`, both derived from the same constant `/home/login`. The real, still-unresolved discrepancy is three-way: `docs/API.md` and ADR-013 document `https://www.dlsite.com/home/login` as the fragment redirect, while `NestOidc.RedirectPath` is `/home/login` (matching `docs/ARCHITECTURE.md`), and the Nest API calls in `DlsiteApiClient.cs` use a third per-account segment `/home/api`. Only a live Nest login can determine which literal the registered flow expects; until then this is a documentation-consistency and verification gap, not a proven functional blocker. No OAuth constants were changed in this pass.

### UI finalization pass — 2026-11-04

Took ownership of the pending OIDC finalization and completed the UI handoff pass above.

- Verified the in-flight OIDC state fix end to end: the authorize-state is retained through WebAuthenticationBroker and the callback must match it plus the exact redirect scheme/host/port/path before any token exchange. Regression coverage: matching, mismatched and missing state, wrong redirect path, authorize URI exposure, and no session published before credential storage (6 OIDC checks).
- Repaired a mojibake'd doc comment that the in-flight edit introduced in `NestOidc.cs`.
- Library: header re-layered into title+count, search with a segmented list/grid/hybrid switch, media chips, then quick filters with the advanced toggle inline; paging (page size + prev/next) is a right-aligned footer. Downloaded cells and hybrid meta use the localized label (no hardcoded "OK"). Tighter rows and a centered empty state.
- Downloads: page heading with speed/session stats and Resume all at top right; Active / Up Next / Completed are separate cards with counts, empty states, per-row state dots and separated error text.
- Settings: section cards (account / environment / download / logging / Linux) with two-column rows; language and proxy combos show localized labels; the manual SID fallback is collapsed behind a debug disclosure with masked input; the proxy URL field enables only in custom mode.
- Detail: header card (thumb, title, maker, type/rating pills), prominent action row with a filled Play button, info card (adds sales date, localized work type, tag chips) and a launch-settings card grouping the locale flag, saved exe, multi-exe picker and status.
- Shell: nav rail brand block with accent mark; navigation behavior and labels unchanged.
- New strings only in `locales/ja.json` + `locales/zh-TW.json`, including download-state labels (extracting, queued) so raw enum names never render.
- Validation (Windows host, managed Release builds for both TFMs, 0 errors): core regression 53 checks passed; headless library UI suite fully green; ten headless-render screenshots (ja + zh-TW; list/grid/hybrid/advanced/downloads/settings/SID-open/detail) captured from the real views with synthetic data in `.local-notes/shots-2026-11-04`. No live account, purchase, download or commercial game launch in this pass.

### Large tag catalog review — 2026-10-17

Reviewed merged PR #19 and successfully fetched the DLsite /maniax/fs reference. Its genre picker includes keyword search, grouped choices and explicit empty-search feedback. The app follow-up renders tag controls in batches of 60, searches the full cached catalog, shows displayed/total and selected counts, and explains empty searches. Selected chips remain available outside the expanded filters.

Tag queries and catalog enumeration reuse parsed per-work tag sets until the JSON changes. Library service/thumbnail/launch notifications are coalesced on a 100 ms dispatcher timer during background metadata loading. Four-request network concurrency and session failure caching from PR #19 remain in place.

Validation: both Release app targets build (existing warnings remain); 72 core checks and 44 headless UI checks pass. New checks cover changed metadata invalidating the parsed cache and selection/search/show-more behavior with 132 tags. No live-account backfill timing or desktop visual inspection was performed; installers were not rebuilt.

### E2E tests, historical bug regressions, and static lint rules — 2026-11-29

- Added `tests/lint_contract_tests.py` and wired `lint_contract_tests.py` + `sdk_contract_tests.py` into both Windows and Linux jobs in `.github/workflows/ci.yml`:
  - ADR-011: forbids F# `sprintf`/`printf`/`failwithf` across `src/DlsiteClient.App/**/*.fs`.
  - ADR-001: forbids reflection `JsonSerializer` calls without `AppJsonContext.Default` and verifies `AppJsonContext` DTO registrations.
  - ADR-013 / ADR-016: forbids `.GetResult()`, `.Wait()`, and `Thread.Sleep` in UI views / `OAuthLogin.fs` / `ThumbCache.fs`, and checks `[<STAThread>]` on `Program.main`.
  - ADR-009: fails on duplicate JSON keys, key/placeholder mismatches between `locales/ja.json` and `locales/zh-TW.json`, and missing referenced locale keys in F# views.
  - ADR-004 / ADR-014 / ADR-022: verifies Nest importer never touches credentials, Material.Avalonia stays removed, and Linux excludes `NestImportPrompt.fs` and `DlsiteClient.Platform.Windows`.
- Fixed 7 dead duplicate JSON keys (`downloads.empty` and `downloads.state.*`) in both `locales/ja.json` and `locales/zh-TW.json` caught by the new locale lint rule. Added `.editorconfig` with UTF-8, indentation, and C# AOT/nullability hygiene severities.
- Backfilled historical bug regression tests and real local-loopback HTTP end-to-end tests in `tests/DlsiteClient.RegressionTests/Program.cs` (now 94 checks):
  - ADR-001 `AppJsonContext` round-trip and live-array / legacy-envelope `GetProductDetailAsync` + protocol-relative `//` URL normalization.
  - ADR-017 Nest `Game/{maker}/{workName}`, root `{maker}/{workName}`, and `{workno}` detection, stale `IsDownloaded` clearing, folder-mtime repair of buggy `LocalUpdateDate == UpdateDate`, `RatingText` / `HasUpdate`, and uninstall-failure retention.
  - ADR-018 / M6 HTTP 401/403 and JSON `meta.code` 401/403 session expiry, credential deletion, idempotency, queue auth-pause, and re-login recovery.
  - M3 split-archive gap detection (`.001` + `.003` -> `IncompleteSplit`) and `ClearCompleted` cache scoping + path-traversal guard.
  - Real loopback TCP/HTTP E2E flows: multi-page purchase sync (55 works) -> HTTP download with session cookie -> HTTP Range resume (`206 Partial Content` and `416`) -> corrupt archive `7z t` triage + `RequestRedownload` save preservation -> mid-download HTTP 401 expiry + re-login auto-resume to `Completed`.
- Backfilled headless UI E2E flows in `tests/DlsiteClient.LibraryUiTests/Program.fs`: M6 session-expiry banner and re-login dismissal in `MainView`, `SettingsView` collapsed masked SID disclosure / proxy URL gating / live locale and log-level persistence, protocol deep-link (`pendingPlayWorkno`) multi-exe picker launch in `DetailView`, and batch uninstall failure retention in `LibraryView`.

### R1: In-app confirmation dialog + Settings ergonomics — 2026-12-02

- Replaced `IShell.Confirm` (Windows `MessageBoxW` and Linux `zenity`/`kdialog` silent-false fallback) with an in-app Avalonia modal confirmation dialog (`DlsiteClient.App.Dialogs.confirmAsync`) across single/batch uninstall (`LibraryView`), corrupt-archive redownload (`DownloadsView`), and Windows Nest path import (`NestImportPrompt` / `App.fs` / `SettingsView`). Added `Dialogs.fs` to `lint_contract_tests.py` UI-thread non-blocking checks.
- Added native folder pickers (`TopLevel.StorageProvider.OpenFolderPickerAsync`) for library, cache, and log directories in `SettingsView`.
- Added `UiAsync.FieldDebouncer` persisted per view instance so concurrent edits across independent settings fields no longer cancel each other, and added inline localized validation errors (`locales/ja.json` + `locales/zh-TW.json`) for empty folders, concurrency (`1–16` / `1–8`), rate limit (`>= 0`), and custom proxy URLs while retaining invalid raw input without silent clamping.
- Validation: `DlsiteClient.App` builds on both `net11.0-windows` and `net11.0` (`PublishAot=false`, 0 errors); `lint_contract_tests.py` + `sdk_contract_tests.py` 12/12 passed; `DlsiteClient.RegressionTests` 94/94 passed; `DlsiteClient.LibraryUiTests` 184/184 passed (new checks cover in-app confirm cancel/accept for uninstall and corrupt redownload, folder picker pick/cancel, invalid settings retention + localized errors, and independent per-field debounce). Native AOT MSI and SteamOS VM AppImage packaging were not rebuilt in this slice.

### R2: Work ID (`RJ`/`BJ`/`VJ`) search + Japanese kana collation — 2026-12-02

- Extended `LibraryService.Query` fuzzy search to match `Workno` alongside `WorkName` and `MakerName` (case-insensitive, supporting `RJ`/`BJ`/`VJ` codes and partial digits), and updated the `library.search` placeholder in `locales/ja.json` and `locales/zh-TW.json`.
- Added shared `LibraryService.JapaneseComparer` (`StringComparer.Create(CultureInfo.GetCultureInfo("ja-JP"), ignoreCase: true)`) and updated `LibraryView` title and maker sorting to collate with `ja-JP` regardless of UI locale, with deterministic secondary tie-breaking (`WorkName` / `Workno`).
- Validation: `DlsiteClient.App` builds on both `net11.0-windows` and `net11.0` (`PublishAot=false`, 0 errors); `lint_contract_tests.py` + `sdk_contract_tests.py` 12/12 passed; `DlsiteClient.RegressionTests` 102/102 passed (RJ/BJ/VJ case-insensitive & partial ID search + kana/dakuten/ASCII `ja-JP` collation); `DlsiteClient.LibraryUiTests` 188/188 passed (title & maker kana sorting ascending/descending); Windows Native AOT `win-x64` (`PublishAot=true`, `TrimMode=partial`, `InvariantGlobalization=false`) ICU smoke binary passed (`アヒル < いう`, `がっこう < さくら`, `alpha < Beta`, `あひる < カラス`). Full MSI/AppImage packaging was not rebuilt in this slice.

### R3: Per-game compatibility and launch profiles

- Added a transactional SQLite migration and independent per-work settings for a Proton/Wine runner, launch arguments, environment variables, and the Windows Locale Emulator toggle.
- Added shared launch-profile validation, isolated platform launch plans, and localized editors in Detail and Settings. Linux restores the AppImage host environment before applying user overrides. Windows uses the configured LEProc.exe and tracks the selected game executable.
- Round 1 review follow-up covers sidebar flush, LEProc saves across navigation, executable Linux runners, and localized protocol failures.
- Round 2 review follow-up queues settings writes off the dispatcher and refreshes reopened Settings after a delayed LEProc picker save while preserving newer drafts.
- Round 3 review follow-up gives the newest LEProc picker precedence across navigation and reports asynchronous settings write failures. A subsequent save can still persist the current settings after a transient SQLite failure.
- Validation on Windows: both Release app targets built with zero errors (`PublishAot=false`). Lint and SDK contracts passed 12/12, regression tests passed 158/158, and headless UI tests passed 234/234.
- The sandbox denied access to the user NuGet config, so the .NET verification reused cached assets with `--no-restore` and `AVALONIA_TELEMETRY_OPTOUT=1`. The regression suite exercised Linux launch plans with isolated fixtures on Windows. Linux-only process execution checks require a Linux run.

### R4: One-click Add to Steam

- Added the localized Detail action for installed works. It updates one Steam account's binary shortcuts atomically, preserves existing AppIDs and custom artwork, and prompts users to restart Steam.
- Astra Round 1 verifies Steam launch lifetime and legacy shortcut migration, refusal while Steam is running, cross-process locking across different temp directories, and rejection of VDFs that exceed the byte or total field budget. Detail checks cover localized running-Steam feedback and three artwork slots after the first of 65 cached covers loses its raw bytes.
- Round 1 Windows verification passed 12/12 lint and SDK contracts, 201/201 regression checks (43 for R4), and 252/252 headless UI checks (18 for R4). Both Release app targets, `net11.0-windows` and `net11.0`, built with zero errors using `PublishAot=false`.
- The sandbox denied access to the user NuGet configuration. The .NET verification used cached dependencies with `--no-restore` and `AVALONIA_TELEMETRY_OPTOUT=1`. Steam tests used isolated userdata fixtures.
- The Unix-only regression checks cover mode 0600 staging and preservation of the existing VDF mode. They did not run on the Windows host, where WSL access was denied. Live Steam and physical Steam Deck Gaming Mode smoke testing remain outstanding.
- Astra Round 2 verifies that a directly launched native child keeps the Steam invocation alive through exit and that LEProc alone still times out. It also verifies that an unchecked executable choice is requested again, a checked choice launches directly next time, and the Steam picker forwards both checkbox states.
- Round 2 Windows verification passed 12/12 lint and SDK contracts, 207/207 regression checks, and 254/254 headless UI checks. Both Release app targets (`net11.0-windows` and `net11.0`) built with zero errors using `PublishAot=false`. The .NET commands used `--no-restore` and `AVALONIA_TELEMETRY_OPTOUT=1` because the sandbox denied access to the user NuGet configuration. A real child returned by a fake launcher exercised native process tracking on Windows. WSL access was denied.
- Astra Round 3 covers a directly launched native child that has already exited when monitoring starts. Its process handle confirms startup, so the launch returns to `Idle` promptly. Wrapped launches still wait for the target executable to appear.
- Round 3 Windows verification passed 12/12 lint and SDK contracts, 208/208 regression checks, and 254/254 headless UI checks. Both managed Release app targets (`net11.0-windows` and `net11.0`) built with zero errors. The sandbox denied access to the user NuGet configuration, so the .NET checks used cached dependencies with `--no-restore` and `AVALONIA_TELEMETRY_OPTOUT=1`. The new test timed out before the fix and reached `Idle` within its one-second deadline after the fix. The first patched regression run passed 202 checks before timing out in the fresh-download fixture. The retry passed all 208 checks.

### R5: Playtime tracking, last played, status & personal notes

- Added lease-owned playtime accounting, per-work play status and notes, and shelves with stable IDs. Library filters and sorts share the same behavior across list, grid, and hybrid views. Detail flushes notes before Back or sidebar navigation and preserves the draft on a failed write.
- Round 1 review follow-up covers window-close flush and retry, deleted shelf recovery, direct Windows process confirmation, duration under SQLite lock contention, overlapping sessions for one work, and owned-session lifetime after window close.
- Initial Windows verification passed 12/12 lint and SDK contracts, 247/247 regression checks (39 R5), and 296/296 headless UI checks (42 R5). Both managed Release app targets (`net11.0-windows` and `net11.0`) built with zero errors using `PublishAot=false`.
- Round 1 Windows verification passed 12/12 lint and SDK contracts, 257/257 regression checks (49 R5), and 306/306 headless UI checks (52 R5). Both managed Release app targets, `net11.0-windows` and `net11.0`, built with zero errors using `PublishAot=false`.
- Round 2 review follow-up makes navigation and window close wait for submitted shelf writes. The headless checks hold a SQLite write lock through Detail close and Library sidebar navigation, then verify commit, localized failure, and retry.
- Round 2 Windows verification passed 12/12 lint and SDK contracts, 257/257 regression checks (49 R5), and 314/314 headless UI checks (60 R5). Both managed Release app targets, `net11.0-windows` and `net11.0`, built with zero errors using `PublishAot=false`.
- Astra Round 3 reopens Library's advanced filters when a shelf write fails, revealing the localized error and retained draft when navigation is canceled.
- Round 3 Windows verification passed 12/12 lint and SDK contracts, 257/257 regression checks (49 R5), and 314/314 headless UI checks (60 R5). Both managed Release app targets, `net11.0-windows` and `net11.0`, built with zero errors using `PublishAot=false`. The extended rename test reproduced the hidden error before the fix and verified the reopened panel, visible error, and retained draft after the fix. The .NET checks used cached dependencies with `--no-restore` and `AVALONIA_TELEMETRY_OPTOUT=1` because the sandbox denied access to the user NuGet configuration.
- The .NET checks used cached dependencies with `--no-restore` and `AVALONIA_TELEMETRY_OPTOUT=1` because the sandbox denied access to the user NuGet configuration. The headless suite checked advanced filters at 960 px in Japanese and Traditional Chinese.

### R6: Smart external open for non-game works

Astra Round 1 follow-up covers protocol and Steam media dispatch, Settings save and retry on navigation and close, Windows executable validation, Linux effective execute access, and Linux open-helper failures.

- Installed audio, images, and videos open in the configured application or the OS default handler. Detail, Library context menus, and desktop protocol launches share media target selection. Games and Other works retain the game launcher.
- Settings saves each external-app path independently on both platforms. Sidebar navigation and window close wait for pending application and Locale Emulator path saves. Write failures retain the draft and show a localized error for retry. Headless verification covers Japanese and Traditional Chinese Detail and Settings layout at 960 px, default and configured dispatch, localized errors, picker and typing behavior, navigation, and the shutdown save drain.
- Initial Windows verification passed 21/21 lint, SDK, and script contracts, 301/301 regression checks (44 R6), and 377/377 headless UI checks (63 R6). Both managed Release app targets, `net11.0-windows` and `net11.0`, built with zero errors using .NET SDK 11.0.100 and `PublishAot=false`. The .NET commands used `--no-restore` and `AVALONIA_TELEMETRY_OPTOUT=1`. The script contracts used PowerShell 7.4.13.
- Verification used recording shells and inspected process start information. Linux-only symlink checks and live desktop-handler launches were outside the Windows verification run.
- Astra Round 1 Windows verification passed 21/21 lint, SDK, and script contracts, 307/307 regression checks (50 R6), and 389/389 headless UI checks (75 R6 and 46 R3). Both managed Release app targets built with zero errors using .NET SDK 11.0.100, `PublishAot=false`, `--no-restore`, and `AVALONIA_TELEMETRY_OPTOUT=1`. Script contracts used PowerShell 7.4.13. The regression suite exercised a malformed Windows executable and real helper exits of 0 and 4. The mode `0601` effective-execute case is Linux-only and was skipped in this Windows run.

- Astra Round 2 isolates rejected SQLite edits from later writes and blocks Settings navigation and close on invalid drafts until corrected or cleared. Windows media applications accept only native `.exe` and `.com` binaries. Configured players on both platforms receive a literal target and start in their own directory. Linux default opens wait up to five seconds initially. Steam waits for delayed helper completion and exits 1 with a localized error on failure or 0 on success. Bare protocol logs delayed failures without holding desktop startup. Detail and Library stay interactive and show delayed failures on the UI thread while active.
- Astra Round 2 Windows verification passed all 21 contract checks, both managed Release builds, all 316 regression checks, and the full headless UI suite, including the 46 R3 checks. Delayed Linux shell exits were exercised with real helper processes on the Windows host.
- Astra Round 3 freezes accepted `SettingsView` mutations at enqueue time, rechecks current drafts when a post-flush `Close()` executes, counts path separators directly for deep-nested target depth ordering, and resolves live controls after validation re-renders in close tests.
- Astra Round 3 Windows verification passed all 21 contract checks, both managed Release builds (`net11.0-windows` and `net11.0`, `PublishAot=false`), 317/317 regression checks, and the full headless UI suite.

### R7: Update backup manager and save-data sync export — 2026-12-03

- Centralized save-file detection in `SaveDataRules`, shared by `InstallStaging` update preservation and `SaveExportService`. `InstallStaging` writes AOT-serialized `.meta.json` (`BackupMetadata` in `AppJsonContext`) alongside `.origin.txt`, validates destination and recovery paths against reparse points on construction and commit, cleans sidecars on rollback, and preserves live saves across both file/directory and nested save-descendant collisions without overwriting staged files for empty save directories.
- Added `WorkDestinationLease` shared across `LauncherService`, `DownloadQueueService`, and `BackupManagerService` so game launches, archive extraction, restore, delete, and prune serialize per canonical install destination across processes.
- Added `BackupManagerService` with GUID backup discovery, verified/legacy/unverified classification, no-follow native handle copying (`RecoveryTreeCopy`, with architecture-specific Linux `O_NOFOLLOW` flags), atomic restore via `InstallStaging` keeping live saves and source backups intact while creating a new safety backup and updating `LocalUpdateDate`, single-backup deletion, and library-wide keep-latest-N pruning revalidated under lock and staged through `.dlsite-client/trash`.
- Added `SaveExportService` with atomic folder save snapshots (excluding destinations inside the install or recovery tree and surfacing optional Linux compatdata prefix hints) and dependency-free Ludusavi `customGames` YAML export with YAML 1.2 scalar validation, glob escaping, and non-overwriting default gated by confirmation.
- Added a collapsed-by-default Backups & Saves card in `DetailView` and a Backup storage card with bounded scrollable prune-target preview in `SettingsView`, localized in `locales/ja.json` and `locales/zh-TW.json`.
- Astra adversarial review converged across three rounds (`VERDICT: APPROVED`): Round 1 added the shared destination lease, `InstallStaging` link validation, Ludusavi overwrite confirmation, locked keep-latest recomputation, no-follow handle copying, file/directory save collision precedence, scrollable prune target identities, and YAML 1.2 scalar filtering; Round 2/3 added nested save-descendant collision checks (requiring a real non-reparse save file), Linux ARM64 `O_NOFOLLOW` flag selection (`0x8000` vs x64 `0x20000`), and full Unicode noncharacter rejection (`U+FDD0..U+FDEF`, all-plane `xFFFE`/`xFFFF`).
- Validation (Windows host, .NET SDK 11.0.100, `PublishAot=false`, `--no-restore`, `AVALONIA_TELEMETRY_OPTOUT=1`): 23/23 lint, SDK, and script contract checks passed; both managed Release app targets (`net11.0-windows` and `net11.0`) built with 0 errors; 359/359 Core regression checks passed; 479/479 headless UI checks passed across `ja` and `zh-TW` at 960 px. File-symlink privilege checks and live Linux runtime / Native AOT MSI / AppImage packaging were outside this Windows run.

### R8: Multi-account merging and unmanaged local folder import — 2026-12-05

- Added multi-account SQLite schema (`accounts`, `work_accounts`, `works.source_kind`) in `LibraryDatabase` with atomic legacy migration, per-account purchase reconciliation (`CommitAccountPurchases`) preserving personal metadata and active download/extract jobs, transactional account removal (`RemoveAccountAndReconcileWorks`), and short-lived connection safety across concurrent callers.
- Extended `AuthSession` with per-account OS credential storage (`session_id:{accountId}`), serialized account mutations (`_mutationGate`), per-account session generation fencing (`RunWithSessionFenceAsync`), identity-checked targeted re-login with credential rollback, transient credential-store outage tolerance (keeping durable `NeedsRelogin` authoritative), and immediate `AccountRemoved`/`Changed` notifications before best-effort remote logout.
- Updated `DlsiteApiClient` and `SettingsAwareProxyHandler` with per-call `sessionIdOverride`, ref-counted proxy transport swaps (`UseCookies = false`, `AllowAutoRedirect = false`), manual bounded redirect handling that scopes `__DLsite_SID` and `Authorization` strictly to approved HTTPS `*.dlsite.com` origins, final-origin checks before session-expiry classification, and full pagination until an empty page.
- Updated `LibraryService` and `DownloadQueueService` with per-account sync serialization, `SyncAllAccountsAsync`, source/account library filtering (`__local__` + linked account IDs), per-work reservation locks shared with local import, conditional install reconciliation (`SetDownloadedIfUnchanged` checking `source_kind` and install fields), single-claim session pinning (`ActiveJobClaim`), unwinding orphan-job cleanup, and link-aware cache directory/filename containment (`TryGetSafeWorkCacheDir`, `SanitizeDownloadFileName`).
- Added `LocalImportService` scanning unmanaged `RJ*`/`BJ*`/`VJ*` folders up to depth 3 (rejecting reparse points and `.dlsite-client` recovery trees), linking existing Nest works without overwriting ownership, hydrating new local works from anonymous public `product.json` with bounded concurrency and offline fallback, and supporting manual metadata refresh and DB-only removal.
- Updated `SettingsView`, `LibraryView`, `DetailView`, `DownloadsView`, `MainView`, `OAuthLogin`, `locales/ja.json`, and `locales/zh-TW.json` (366 keys each) for multi-account management, local folder import, account/source filtering, partial-expiry notices, and unmanaged-local detail actions.
- Independent different-model review via Magpie (`group/judge` across 8 rounds + cross-family `zcode/GLM-5.4` review) converged to `VERDICT: APPROVED`, hardening origin-scoped credential forwarding across redirects, link-aware cache containment, SQLite connection thread safety, claim-registration/account-removal races, legacy pre-R8 ownership migration, conditional reconciliation, and view-disposal guards.
- Validation (Windows host, .NET SDK 11.0.100, `PublishAot=false`, `--no-restore`, `AVALONIA_TELEMETRY_OPTOUT=1`): 23/23 lint, SDK, and script contract checks passed; both managed Release app targets (`net11.0-windows` and `net11.0`) built with 0 errors; 446/446 Core regression checks passed; 527/527 headless UI checks passed across `ja` and `zh-TW` at 960 px. Live multi-account OAuth login, file-symlink privilege checks, and Windows Native AOT MSI / Linux AppImage packaging were outside this Windows run.

### R9: Update changelogs, patch-conflict warnings, gamepad navigation, MSI discoverability & app updates — 2026-12-05

- Added `RevisionHistoryService` and `DlsiteApiClient.GetWorkRevisionsRawAsync` posting `workno` to `POST /{siteId}/product/revision/ajax` with origin-scoped session cookies, soft-fail semantics (never expiring auth sessions on HTTP 401/403 or geo-blocks), 512 KiB response cap, per-session single-flight caching with per-caller cancellation isolation, defensive AOT-safe `JsonDocument` parsing, and a linear-time quote/comment/script-aware HTML revision-container parser.
- Added `ModArtifactDetector` scanning install directories off-UI with ancestor reparse-point checks, `File.GetAttributes` access-error classification, `MaxDepth = 16` / `MaxEntries = 20,000` bounds (reporting truncation as `ScanIncomplete`), known mod tool vs possible conflict classification, and `.dlsite-client` exclusion. Added shared `UpdatePreflight` routing all Detail and Library update actions through one bounded confirmation dialog only when conflicts or incomplete scans exist.
- Added Avalonia 12 `XYFocus` directional navigation, focus scroll tracking (`BringIntoView`), expanded `:focus-visible` rings in `WabiSabi.fs`, modal dialog focus capture/restore and active-modal activation tracking (`Dialogs.fs`), non-conflicting keyboard/Steam-Input shortcuts (`Escape`/`BrowserBack`/`Alt+Left` back/nav-focus, `Ctrl+PageUp`/`Ctrl+PageDown` tab cycle), and opt-in active-window-gated native gamepad polling (`IGamepadSource`, `WindowsGamepadSource` XInput, `LinuxGamepadSource` joydev with `O_NONBLOCK | O_CLOEXEC`, and `GamepadActionTranslator` deadzone/repeat/neutral-latch).
- Generated multi-resolution Wabi-Sabi app icon assets (`packaging/assets/dlsite-client.ico` and 256×256 `dlsite-client.png`), wired `<ApplicationIcon>` for Windows, replaced the AppImage 1×1 placeholder, configured `Product.wxs` (`Manufacturer="Phil Lui"`, `ARPPRODUCTICON`, `ARPNOMODIFY="1"`, `ARPURLINFOABOUT`, shortcut icons), and extended `scripts/test-msi.ps1` and `tests/lint_contract_tests.py`.
- Added passive GitHub Releases update checking (`AppUpdateService`, `AppSemVer`, `GitHubReleaseDto` in `AppJsonContext`) over a dedicated cookie-free `"github-updates"` HTTP client with a shared 10 s overall deadline, 256 KiB cap, bounded `api.github.com` redirects, strict SemVer 2.0 arbitrary-length core & prerelease comparison, release-URL origin validation, per-check ownership fencing, `SettingsView` toggle + manual check, and a version-keyed dismissible `MainView` banner. Updated `locales/ja.json` and `locales/zh-TW.json` (394 keys each).
- Independent adversarial review via Magpie `group/judge` converged across 9 rounds to `VERDICT: APPROVED (0 actionable findings)`, hardening the overall GitHub check timeout, per-check in-flight ownership, passive+manual coalescing, `File.GetAttributes` & depth-truncation handling, modal dialog activation tracking, FuncUI live-state button handlers, and quote/comment/script-aware HTML revision parsing.
- Validation (Windows host, .NET SDK 11.0.100, `PublishAot=false`, `--no-restore`, `AVALONIA_TELEMETRY_OPTOUT=1`): 24/24 lint, SDK, and script contract checks passed; both managed Release app targets (`net11.0-windows` and `net11.0`) built with 0 errors; 514/514 Core regression checks passed (68 R9 checks); 589/589 headless UI checks passed (62 R9 checks) across `ja` and `zh-TW` at 960 px. Physical Steam Deck Gaming Mode controller checks, live DLsite revision responses, and Windows Native AOT MSI / Linux AppImage packaging were outside this Windows run.
