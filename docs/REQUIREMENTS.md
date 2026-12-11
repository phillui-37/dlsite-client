# Requirements — DLsite Client

Clean-room Nest replacement for library management only. Windows, Linux (SteamOS), and macOS (Apple Silicon) support. Store browsing and purchasing are outside scope.

## Library

- Filters: All / Games / Images / Videos / Audio / Other + work-type checkboxes; fav / hidden / downloaded / update available; tag filter with background loading
- Filter chrome stays **collapsed by default**. Keep search, view, and sort available in the compact catalog header. Place media, status, work-type, tag, and column filters behind one clearly labelled disclosure with a localized active-filter count; keep the reset action there. Show result count, page size, and page navigation in the results footer.
- Work-type codes shown via i18n / Nest work-type names (never raw-only when a label exists)
- Modes: list (selectable sortable columns), grid (thumb + title), hybrid
- Columns: purchase date, title+thumb (fixed), maker, work format, store rating as text `x/5` (default `0/5`, no stars), sales date, download flag only, extract size separate; **no Viewer**
- **Paging:** default page size 20; user may choose 50 or 100
- Preserve library filters, search, tags, sort, page, selection, and filter disclosure state when navigating away and returning. Clamp the current page when result counts or page size change, and allow next/previous navigation through every page.
- Explicit Update button when update exists (all modes). Update = purchase `update_date` newer than local revision stamp (`LocalUpdateDate`). Our extracts stamp on finish; Nest-imported folders infer stamp from install folder mtime (never assume equal to remote `update_date`).
- Library header provides an Update all button showing the count of updatable works in the current filtered catalog (across all pages), disabled when zero; clicking it queues all of them as updates and routes to Downloads while preserving Library state.
- Context menu: install / uninstall / fav / hide
- Multi-select: batch Download, Update, Uninstall (confirm)
- Double-click → detail page
- Search: case-insensitive fuzzy title, maker and work number (including RJ/BJ/VJ IDs).
- Sort title and maker using Japanese (`ja-JP`) collation in either direction, independent of the UI language; other sort columns retain their existing ordering.
- Metadata + thumbnails load **off the UI thread**; placeholders/skeletons until ready; thumbs fill in as fetches complete
- **Local install detect:** reconcile library folder against purchases. Nest layout is `{libraryDirectory}/Game/{makerName}/{workName}` (also accept `{makerName}/{workName}` and `{workno}` at the library root). Run after purchase sync and on library view boot (off UI thread). Downloaded column header must fit full i18n label (no clip).
- **Library boot and sync entry:** library view boot loads work-type names and runs local install detect only; purchase sync is never started automatically from library boot. When the user is signed in and no work is stored, the library empty state offers the existing Sync action, run off the UI thread, with a busy state and a visible localized failure.
- **Sort control:** the sort column and direction are selectable in every mode (list headers stay as a shortcut); grid and hybrid must not show an order the user cannot see or change.
- **Uninstall failure:** when the installed folder cannot be deleted, keep the installed state and show a localized failure. Batch uninstall reports that at least one work failed.

## Tags

- Prefer Nest `Product.tags`; fallback `product.json` genres; HTML scrape last resort with geo-block soft-fail
- Never block library/download on tag fetch

## DLC

- Probe Nest + `product.json` for parent/DLC; if no clean signal, **ignore feature** (no scrape)

## Downloads (in-window tab)

- Steam-like: Active / Up Next (manual reorder) / Completed — no Nest popup window
- Cache download with HTTP Range resume; extract to library; delete related cache
- zip / rar / 7z + split archives via external 7z
- Concurrent download/extract caps; extract default concurrency 1
- DL fail → resume; extract fail → integrity test (`7z t`); corrupt → re-download; OK → retry extract
- Clear on the completed list removes completed, failed, and corrupt rows, and deletes that work's `{cache}/{workno}` folder only
- Rate limit + HTTP(S) proxy in settings
- UI must not crash on large queues / big extracts

## Launcher

- Scan EXEs; multi-exe picker + “always use”; persist per workno
- Protocol `dlsite-client://play/{workno}`
- Per-work Japan locale launch flag

## Smart external open (R6)

- Classify audio, image, and video works centrally, including `ICG` as Images. Games and Other works, including unknown or empty work types, retain the game launcher.
- Installed non-game media uses a category-specific external-open action instead of game executable controls. Never embed a media viewer or player (ADR-006).
- Optional absolute audio-player, image-viewer, and video-player paths apply immediately from Settings on both platforms. Empty values use the OS default application. Invalid drafts remain visible with a localized error and are never persisted. An invalid saved path reports an open error.
- Sidebar navigation and window close await pending external-app and Locale Emulator saves. Invalid drafts block navigation and close until corrected or cleared. A failed write keeps Settings open with the draft and a localized error for retry on the next navigation or close attempt. Later successful saves exclude rejected edits. Windows accepts directly launchable `.exe` and `.com` binaries only. Linux requires effective execute access.
- Both bare play protocol requests and Steam shortcuts use the media opener for external media. Linux default opens return after at most five seconds of waiting for the helper. Steam awaits any remaining helper lifetime and returns 0 on success or 1 with a localized error on failure. Bare protocol requests start the desktop without waiting for a pending helper and log delayed failures. Detail and Library stay interactive while the helper runs and show a localized error if it later fails while the view is active.
- Configured applications receive the full target as one literal `ArgumentList` entry and start in their own executable directory on both platforms. Linux restores the host AppImage environment before opening media.
- Resolve media deterministically, ignoring reparse points and `.dlsite-client` subdirectories. Prefer playlists for audio and book files for images. A custom audio application opens the install folder when there are multiple tracks and no playlist. Missing matching files fall back to the install folder. An unavailable install folder or a failed launch shows a localized error.
- Detail exposes localized external-open errors and identifies the active opener. Detail, Library context menus, and protocol dispatch use the same media opener. External opens bypass game launch argument and environment validation.

## Settings

- Logout, cache/game folders, start on login (Windows Run key / Linux XDG autostart)
- UI language ja / zh-TW (locale JSON files)
- Download concurrency, rate limit, proxy
- Log level + log path; rotation fixed in app (not user-configurable)
- Nest path import confirm-only (no credentials) — Windows Nest `settings.xml` only
- Optional Linux **Proton path** override for launching Windows EXEs, plus a **Use discrete GPU** toggle (default on) with detected GPU / missing-driver status
- **Apply changes immediately** (no separate Confirm / OK); network/IO from settings must not block the UI thread

## Auth

- OAuth on login.dlsite.com → Nest login POST → store SID in OS credentials (Windows Credential Manager / FreeDesktop Secret Service)
- **Session expiry (M6):** on Nest auth failure (e.g. 401 / login-required body), clear stored SID, surface re-login UI, and pause the download queue until signed in again

## Linux (M5)

- XDG dirs for app data / library / cache / logs
- Protocol handler + autostart via `.desktop`
- Launch Windows game EXEs via Proton (auto-detecting Steam libraries, user/system `compatibilitytools.d`, and `STEAM_EXTRA_COMPAT_TOOLS_PATHS`) when available, falling back to Wine when no Proton is installed; native binaries run directly
- Prefer discrete GPU offload on hybrid-GPU Linux systems when driver support is active (NVIDIA PRIME + `MESA_VK_DEVICE_SELECT`, or Mesa `DRI_PRIME` + `MESA_VK_DEVICE_SELECT`); when a discrete GPU lacks working driver support, surface distro-specific installation guidance based on `/etc/os-release`
- Ship as **AppImage**

## i18n

- ja + zh-TW; strings only in `locales/*.json`

## Library UI refresh (2026-10-16)

- Use a compact navigation rail, a clear library heading, and a separate content surface.
- Keep advanced filters collapsed behind one control. Use keyboard-focusable buttons for navigation and filter actions.
- Keep table headers and rows in the same horizontal scroll area.
- Show Update actions in list, grid, and hybrid modes.
- Proton launch must set a persistent per-install prefix and the Steam client path.

- Downloads has a Resume all button. It queues paused and failed jobs in one operation, preserves partial cache and queue order, and respects the auth pause. Completed, active, and corrupt jobs are unchanged.
- Re-queueing a completed work replaces its completed queue row. SQLite keeps one row per work number.

## Install integrity and platform completion (2026-10-16)

- Extract into a separate folder on the library filesystem. Failed or cancelled extraction must leave the installed work unchanged.
- On update, retain the entire previous installation under `.dlsite-client/backups`. Preserve files absent from the new archive and known save files in the new install. Keep conflicting old files in the backup. Never delete the backup as part of update or cache cleanup.
- If replacement fails, restore the old installation. Use the recorded install path when updating an imported work.
- Discover Windows EXEs without case sensitivity. On Linux also discover executable ELF files and executable scripts. Ignore symlinks during recursive discovery.
- AppImage protocol and autostart entries use the persistent `APPIMAGE` path and proper desktop-entry quoting.
- Find Linux 7-Zip through PATH (`7zz`, `7z`, `7za`); do not require Windows executables.
- Windows MSI uses standard wizard, destination choice, progress, completion, cancellation and maintenance dialogs. Keep per-user and all-user scope options. Uninstall must retain library, cache, settings and save data.
- SteamOS validation uses a new isolated VM. Never attach host physical disks or the real game library to recovery tools.
- Ship 7-Zip with MSI and AppImage, including its license. A standard install must extract archives without a separate 7-Zip install.

## SteamOS runtime completion

- Bundle WebKitGTK, its helper processes, resources, dependencies and license notices in the AppImage. Do not require changes to SteamOS system packages.
- Restore host loader and runtime environment when starting games or host desktop tools.
- Keep Wine prefixes per installation outside the game directory. Prefer umu-run when available for Proton outside Steam; discover custom Proton tools and external Steam libraries.
- Validate the produced AppImage in the isolated VM, including extraction fallback and login page rendering. Use credentials explicitly supplied for the test; keep values out of logs and remove temporary credential text files after testing. Record untested hardware and account checks explicitly.
- Linux session storage must use Secret Service. Bundle secret-tool, report a failed store operation, and do not silently write session secrets to a file.
- Direct Proton launch uses the Steam Linux Runtime required by `toolmanifest.vdf` when installed, and falls back to launching Proton directly on the host (logging a warning) when neither `umu-run` nor that Steam Linux Runtime is installed (see ADR-037). Run launch preparation and prefix creation off the UI thread.
- Use WebKit software rendering when no DRM render node exists. This must not alter the rendering environment of launched games.
- Protocol registration must create a new XDG config directory before calling xdg-mime.
- Include a private Mesa software renderer for WebKit when no DRM render device is available; use host GPU drivers when a render device exists.
- AppImage packaging writes a new image before replacing an existing artifact, so an open test image cannot cause Text file busy.
- On KDE, activate the installed Secret Service compatibility daemon when org.freedesktop.secrets has no owner. Do not change an existing user wallet. The isolated VM may use a new test wallet for storage and persistence checks.

- A credential lookup timeout must let startup continue without a session. A credential-save timeout must remain a login error.

## Nest integration platform scope

- Nest installation discovery, configuration/path import and first-run import prompts are Windows-only. Linux must not show import controls or run import discovery, prompts or import-state writes. Keep ordinary library folder selection and local install detection on Linux.

- Enforce Nest integration scope at compile time. Use the Windows TFM symbol and conditional source/project entries. The Linux app must have no Nest import module, importer service registration or import UI code, and must not reference the Windows platform assembly.

## Batch selection identity

- Bind rendered library rows to Workno, across list, grid and hybrid views. Sorting, filtering, paging and redraws must not move batch selection to another work.
- Only a user checkbox action changes batch selection. Applying checked state during rendering must not change selection.
- Add a headless UI regression that sorts by update availability, checks a visible work and verifies that unrelated works stay unchecked.

## Library filters and detail folders — 2026-10-17

- Add an update-available library filter using WorkItem.HasUpdate. Combine it with existing filters and reset paging on change.
- Keep tag filtering visible even when no tags are cached. Opening it loads missing tags for all library works off the UI thread, with bounded concurrent requests and per-session attempt caching. Opening detail also loads missing tags. Persist tags without changing install or download state.
- Prefer purchase API tags, then store-section product.json genres, then genre links in a product page's main_genre block. Ignore other page links. Missing/blocked/failed metadata leaves tags blank; do not bypass geo-blocks or invalidate the login session.
- Detail shows an Open game folder action when an existing install directory is available. Use the platform shell and report failures with the existing status text.
- Store fallback labels in locales only. Tag filter matches a complete tag, not a substring.

## Game launch status and duplicate prevention

- Show a spinner after Start is pressed, including launch preparation. Clear it when the selected executable's process appears. A process appearing does not prove its window is ready.
- Poll process names, with executable paths where available. On Wine, match the selected EXE name and command-line path rather than the Wine/Proton wrapper process.
- Prevent another launch of the same executable while it starts or runs, across application instances and protocol launches. Use a file lease outside the game directory. Release it on failure, timeout or process exit.
- Stop waiting after three minutes and show a localized timeout error. A later retry is allowed. A launcher that starts a different executable cannot be tracked reliably by the selected name.
- Keep launch monitoring off the UI thread. Use injected process checks and short timeouts in tests.

## Release 0.1.2

- Ship the approved library, platform, installer, filter, tag and launch changes as v0.1.2. Produce a fresh Windows Native AOT MSI and Linux AppImage; publish release assets and SHA-256 checksums to the existing repository.
- Run core/UI tests and package checks before publishing. Remove obsolete images, duplicate payloads and test output; retain local conversation records, final validation logs and the reusable VM.

## Local GitHub Actions runners and release pipeline

Run trusted CI and release workflows exclusively on the self-hosted `ai-infra` runners (Windows workstation for MSI + release publication, XPS Podman Ubuntu 24.04 for Linux tests + AppImage, MacBook Pro ARM64 for macOS tests + DMG). Validate manifest version parity (`DlsiteClient.App.fsproj` SemVer, `Product.wxs` numeric MSI core, and `v*` git tag on tag builds) before building. Emit versioned Windows MSI, Linux AppImage, and macOS Apple Silicon DMG artifacts, verify MSI `ProductVersion` during installer checks, clean self-hosted staging directories before download and after publish, generate UTF-8 no-BOM LF `SHA256SUMS.txt`, mark SemVer prerelease tags with `--prerelease`, support uploading assets to an existing draft release, and refuse to overwrite an already-published release. Hold release publication until `verify-version`, `windows`, `linux`, and `macos` pass.

## Credential helper early exit

If the Linux credential helper closes its input before reading a session value, return the existing Secret Service unavailable error. End the helper process and do not write a plaintext fallback. Test with input larger than the pipe buffer so the race is repeatable.

## Linux first-run app data

A missing XDG configuration directory must still resolve to an absolute user app-data path. Services may create it on first run. Never fall back to the AppImage working directory, which is read-only.

Resolve the launch-lease directory before XDG_DATA_HOME exists as well. A first game launch must not create lock files in the AppImage mount.

## Personal build-host installer checks

MSI tests must not upgrade or remove an installed copy on this PC. Check all related products by UpgradeCode before installing. Manual tests refuse an occupied host; CI may explicitly skip installer execution while still building the release package, with a visible notice.

## UI finalization pass — 2026-11-04

- Library keeps a compact heading/search row and view/sort controls. Media/status/work-type/tag/column controls share a collapsed disclosure with a localized active-filter count and reset action. Result count and paging sit in the footer. Filter, sort, selection and paging behavior is preserved.
- Downloads shows a page heading with session stats and Resume all; Active / Up Next / Completed are separate cards with counts and empty states. Job rows show a state dot, separated error text and per-state actions.
- Settings uses section cards with two-column rows. The manual SID fallback stays collapsed behind a debug disclosure and masks its input; language and proxy choices render localized labels.
- Detail groups work data into header, actions, info and launch-settings cards; the launch action is visually primary. Work-type and downloaded cells always render localized labels.
- Download job state names (extracting, queued) come from locales, not enum names.

## Library tag filtering refresh

- Replace the single tag dropdown with searchable multi-select checkboxes in a bounded, scrollable filter surface. Keep advanced sections collapsed by default.
- Default to matching all selected complete tags; offer matching any selected tag. Show selected tags with removal actions and a clear action, including when the filter section is collapsed. Tag search only narrows available choices.
- Fetch missing tags with at most four concurrent requests, deduplicate overlapping detail/library requests, cache failed attempts per session, and keep caller cancellation retryable. Publish tags as each work completes; cached tags remain usable while loading.
- Retain cached fallback tags when purchase sync has no API tags. Never change install state while saving metadata.

## Large tag libraries follow-up

- Render tag choices in batches of 60, with show-more and search across the full catalog. Show displayed/total and selected counts, and an explicit no-search-results message. Keep selections when searching or expanding choices.
- Reuse parsed tag sets per work until its tags JSON changes. Coalesce library view refreshes during metadata backfill to keep the UI responsive.

## Wabi-sabi UI — 2026-11-07

- Replace Material presentation with Avalonia Simple and a shared paper/charcoal/clay/moss palette. Keep the locked FuncUI stack and all service behavior.
- Keep focus, hover, pressed, selected and disabled states legible. Show selected navigation with an edge marker and weight.
- Library filter/view controls must fit 960, 1280 and 1440 desktop widths in ja and zh-TW; table columns retain shared horizontal scrolling.
- Grid/hybrid works accept keyboard focus and Enter to open detail. Selection checkboxes have localized accessible names.
- Bound the settings form width and detail-tag height; keep detail actions spaced and the installed work's Play action primary.
- Use an indeterminate busy indicator for launch preparation/start. No Material-specific shape is required.

## In-app confirmation and Settings ergonomics (R1)

- Use an in-app Avalonia modal confirmation dialog (`Window.ShowDialog`) on both Windows and Linux/SteamOS for single/batch uninstall, corrupt-archive redownload, and Windows Nest path import. Do not rely on OS `MessageBoxW`, `zenity`, or `kdialog`, and never block the UI thread while awaiting confirmation.
- Provide native folder pickers (`StorageProvider.OpenFolderPickerAsync`) alongside text inputs for library, cache, and log directories in Settings. Selecting a folder applies immediately; cancelling preserves the current path.
- Debounce Settings text inputs independently per field so editing one setting never cancels another field's pending write.
- Validate Settings inputs inline with localized errors instead of silently clamping or persisting invalid values:
  - Library, cache, and log folders must be non-empty.
  - Max concurrent downloads: integer `1–16`.
  - Max concurrent extracts: integer `1–8`.
  - Rate limit (MB/s): finite number `>= 0`.
  - Custom proxy URL: valid `http`, `https`, `socks4`, `socks4a`, or `socks5` absolute URI with host when proxy mode is `custom`.
- Retain invalid user input in the field so the user can edit it; persist only valid values.

### R3: Per-game compatibility and launch profiles

- Store each work's runner override, argument text, environment text, and Windows Locale Emulator toggle locally. Library refreshes preserve these settings.
- On Linux, native targets run directly. Windows games use the per-work runner, global runner, or automatic selection in that order. The runner picker includes Steam, GE-Proton, Wine, and a custom path. Automatic selection skips non-executable runners, and a non-executable explicit override produces a localized error.
- On Windows, configure the user-installed LEProc.exe in Settings. The per-game Locale Emulator toggle and Japan locale hint are independent. Leaving Settings saves the latest valid LEProc path even if validation is still pending. A reopened Settings page reflects an accepted picker result unless the user has started a newer draft.
- Validate argument and environment drafts before launch and save valid pending edits before Play, EXE confirmation, or navigation via Back or the sidebar. Show invalid drafts and launch configuration failures in the active UI language. Protocol launches also show the localized reason a launch could not be prepared.

## R4. Add to Steam

Installed works can be added or updated from Detail. The shortcut launches the
persistent client with `--steam-launch dlsite-client://play/{workno}`.
The Steam invocation lasts until the tracked game exits. When executable selection
is required, closing or cancelling the picker ends the invocation. The Steam
picker starts with “always use” unchecked. A launch saves the executable choice
only when “always use” is checked.
Registration requires Steam to be closed and rejects shortcut files over 16 MiB
or 100,000 total fields, including when an update would exceed either limit.
The app selects one Steam account and locks its canonical account directory across
client processes. On Unix it stages files with mode 0600 and preserves the existing
shortcut file's mode on replacement. It reports the account ID on success and
prompts for a Steam restart. Cached cover artwork fills vacant grid slots, including
after raw-byte eviction if the decoded cover is still cached. Shortcut registration
succeeds when artwork is unavailable.

## R5. Playtime, status, shelves, and notes

Confirmed launches queue their start timestamp immediately and add whole elapsed seconds at exit. The latest confirmed start wins when sessions overlap. Duration ends at observed game exit, even if the start write is still waiting on SQLite. Only the launch that starts the game under the executable lease records playtime. A confirmed run can add zero seconds. Closing the main window keeps owned monitors alive in the background until their games exit and duration commits. A forceful process kill preserves the confirmed start if SQLite has already committed it.

Library sorts by last played and playtime place never-played works at the end in both directions. Equal values use ascending ordinal work numbers. Status and shelf filters combine, survive navigation, and reset pagination when changed.

Detail saves play status and shelf membership immediately. Saving a new shelf and assigning it to the current work is atomic. Shelf names use trimmed text, reject empty names and NUL, and are unique under SQLite NOCASE. Notes preserve whitespace and line endings, strip NUL, and allow up to 10,000 UTF-16 code units. Empty notes are stored as NULL. Back, sidebar navigation, and window close flush pending notes and launch profile changes. A failed write keeps Detail open with the draft and a localized error so the user can retry. A shelf assignment becomes obsolete when another instance deletes that shelf. Detail discards the assignment, refreshes the shelves, and saves any remaining edits.

Round 1 Windows verification passed 12/12 lint and SDK contracts, 257/257 regression checks (49 R5), and 306/306 headless UI checks (52 R5). Both managed Release app targets, `net11.0-windows` and `net11.0`, built with zero errors using `PublishAot=false`.

## R7. Update backup manager and save-data sync export

- Discover retained update backups under `{parent}/.dlsite-client/backups/{guid}` for known work install paths and library roots, skipping reparse points and symlinked directories.
- Record companion metadata (`Workno`, UTC backup timestamp, and previous `LocalUpdateDate`) beside new backups alongside `.origin.txt`. Treat legacy backups without companion metadata as verified only when `.origin.txt` unambiguously matches the work's normalized install path, and label their timestamp as approximate. Unverified or ambiguous backups remain read-only and are excluded from automatic restore and automatic pruning.
- Share a cross-process lease per canonical install destination across launch monitoring, extraction and commit, restore, delete, and prune, and refuse mutation while the work is launching, running, downloading, or extracting.
- Restore reads backup entries through verified no-follow handles and copies them into a fresh `InstallStaging` stage directory and commits atomically: live saves take precedence even when the backup entry has a conflicting file or directory type, the pre-restore installation becomes a new safety backup with its recorded revision metadata, and the source backup remains intact on both success and failure. After a successful restore, update `LocalUpdateDate` to the backup's recorded revision (or `null` for legacy backups so available updates are not hidden).
- Provide per-backup delete and library-wide keep-latest-N pruning (`0–20`, default `1`). The prune confirmation lists each exact target. Under the destination lease, recompute the current keep-latest set and intersect deletion candidates with confirmed IDs. Both operations reject reparse points and stage removal through a same-volume trash directory before deleting sidecars and files.
- Share one save-detection predicate between `InstallStaging` and save export (`save`/`saves`/`savedata` directories; `.sav`/`.save`/`.rpgsave`/`.rmmzsave` extensions; `Save*.rvdata`/`rvdata2`/`rxdata`).
- Export save snapshots as a folder copy into a user-chosen directory (refusing destinations inside the install or recovery tree), staged in a sibling temp folder and renamed atomically. Report zero matched saves explicitly without creating an empty folder. On Linux, surface an existing per-install compatdata prefix path as a read-only hint.
- Export an optional dependency-free Ludusavi `customGames` YAML fragment (`.yaml`) with safe single-quoted YAML scalars and glob-escaped paths, ready to merge into Ludusavi's `config.yaml` for Syncthing/Rclone cross-device sync. Reject unsupported characters in YAML paths, sanitize display names, and require explicit confirmation before atomically replacing an existing export.
- Expose per-work backups and save export in a collapsed-by-default section on `DetailView`, and library-wide backup storage summary + prune controls in `SettingsView`. Run all scanning, copying, restoring, and pruning off the UI thread, and keep controls usable at 960 px in both `ja` and `zh-TW`.

## R8. Multi-account merging and unmanaged local folder import

- Support linking multiple DLsite accounts into one deduplicated library catalog (`works.workno` remains unique). Store only non-secret account metadata (`account_id`, `display_name`, `login_id`, active flag, expiry state, timestamps) and `work_accounts` ownership in SQLite; store per-account session secrets strictly in the OS credential store (`ICredentialStore`) under `session_id:{account_id}`.
- Migrate an existing single-account session cleanly on first restore using a durable migration marker (`r8_legacy_account_migrated`) without re-importing deleted credentials after the user removes their last account. Enforce at most one active account in SQLite and switch accounts transactionally.
- Every authenticated Nest API call and download uses an immutable `(accountId, sessionId, credentialGeneration)` snapshot rather than mutating a shared global session token; automatic cookie storage is disabled on the shared HTTP handler so cookies never bleed between accounts or public requests. Missing credentials fail closed. HTTP 401/403 or `meta.code` 401/403 invalidates only the affected account under a serialized account mutation gate (and only when its credential generation still matches), leaving other healthy linked accounts usable. Re-login onto an existing target account rejects mismatched OIDC identities before writing credentials and restores prior credentials if DB commit fails.
- Reconcile an account's purchase ownership only after a complete, successful paginated sync (rejecting non-success `meta.code` envelopes, missing purchase arrays, and page-limit truncation), fencing commit under the account mutation gate against concurrent account removal, expiry, or re-login. When multiple accounts own the same `workno`, merge into one catalog row with all owning accounts recorded.
- Downloads resolve an authenticated owning account for `workno` (preferring the active account when it owns the work, then any other healthy owning account; falling back to the healthy active session only for pre-R8 legacy `nest` rows with no recorded owners). Each claimed worker retains its initial session snapshot through completion and expiry handling. Unmanaged `local` works without an owning account cannot be queued for Nest download or update and hide download/update actions in UI.
- Removing an account (or dropping a work's final owner during purchase reconciliation) revokes/clears credentials under the account gate, deletes removed ownership in one transaction, converts exclusive works that are downloaded or have personal customizations (favorites, hidden flag, playtime, last played, play status, notes, launch profile, selected executable, or shelf membership) to `source_kind = 'local'`, and removes untouched cloud-only orphan rows. A later sync under any linked account promotes a matching `local` work back to `nest` while preserving personal metadata and install paths.
- Provide an unmanaged local folder scanner (`LocalImportService`) that validates the selected root and all ancestor directories against reparse points and `.dlsite-client` recovery trees, then walks up to depth 3 (skipping `.dlsite-client` and reparse points/symlinks) to find folders whose names contain an ASCII work ID (`RJ`/`BJ`/`VJ` followed by 6–8 ASCII digits on alphanumeric token boundaries) without recursing inside matched work directories.
- When an imported `workno` already exists in the catalog, coordinate with `DownloadQueueService` per-work reservation so queued or active downloads are never redirected, preserve Nest ownership and personal metadata, and link `install_path` only when no valid install path currently exists on disk. Preserve an unmanaged local work's recorded external `install_path` while its volume is temporarily offline so reconciliation restores it when the drive returns. For new works, hydrate metadata from public `product.json` (max 4 concurrent requests, 15 s timeout, store section inferred from `RJ`/`BJ`/`VJ` prefix with fallback) using AOT-safe `JsonDocument` parsing resilient to unexpected field types; soft-fail offline/geo-blocked lookups by importing with a folder-derived fallback title and reporting the fallback count. Refreshing metadata is restricted to unmanaged `local` works both before lookup and inside SQLite.
- Expose account management (list, add via OAuth, set active, re-login, sync one, sync all, remove with confirmation, collapsed manual SID fallback) and local folder import in `SettingsView`; add an Account / Source filter (All / per linked account / Local imports) inside `LibraryView` advanced filters; show account ownership or local-import badge on `DetailView` along with Refresh Metadata and DB-only Remove from Library (never deleting files on disk, with confirmation) for unmanaged local works. Keep all UI operations off the UI thread (`UiAsync`) and usable at 960 px in `ja` and `zh-TW`.

## R9. Update changelogs, patch-conflict warnings, gamepad navigation, MSI discoverability & app updates

- **Update changelogs:** Fetch work revision history lazily off the UI thread via `POST https://www.dlsite.com/{siteId}/product/revision/ajax` (`siteId` constrained to ASCII letters, defaulting to `maniax`), attaching an owning/active account's `__DLsite_SID` only on approved `*.dlsite.com` origins and never invalidating the login session on HTTP 401/403, geo-block, or parse failure. Cap response reads at 512 KiB and parse defensively (JSON arrays/envelopes/date maps or revision-marked HTML date rows, rejecting login/unrelated pages) into at most 50 plain-text entries cached per session by `(workno, siteId, locale, sessionKey)` with single-flight deduplication and per-caller cancellation. Surface a collapsible Update History card on `DetailView` (non-local works) distinguishing loaded entries, verified empty history, and unavailable responses.
- **Patch-conflict warnings:** Scan candidate install directories off the UI thread before queueing any update (`DetailView` Update, `LibraryView` row/grid/hybrid Update, batch Update, and Update All). Validate the install root and ancestors against reparse points (treating access/I/O failures as incomplete scans rather than clean installs), skip `.dlsite-client` and links, and bound traversal depth (`<= 16`, marking depth truncation incomplete) and total inspected entries (`<= 20,000`). Detect known mod/translation/patch directories (`BepInEx`, `MelonLoader`, `XUnity.AutoTranslator`, `AutoTranslator`, `Translator++`, `ReiPatcher`, `IPA`, `Sybaris`, `Mods`, `Mod`, `tl` under root or `game/tl`) and files (`doorstop_config.ini`, `winhttp.dll`, `version.dll`, `dinput8.dll`, `dsound.dll`, `dxgi.dll`, `opengl32.dll`, `patch*.xp3`, `patch.rpa`, `translation.rpa`, `AutoTranslatorConfig.ini`, `BepInEx.cfg`, `MelonPreferences.cfg`, `*.trans`), reporting generic DLLs and `Mods` folders as possible conflicts and surfacing incomplete/truncated scans explicitly. When any candidate has detected artifacts or an incomplete scan, show one in-app modal confirmation (`Dialogs.confirmWithDetailsAsync`, bounded detail list) before enqueueing the confirmed snapshot; unmodified installs queue without extra prompts.
- **Controller / gamepad focus navigation (Steam Deck Gaming Mode):** Enable Avalonia directional focus (`XYFocusNavigationModes.Enabled`) on the main window and modal dialogs, keep focused elements scrolled into view (`BringIntoView`), and render clear `:focus-visible` focus rings across buttons, work cards, checkboxes, combo boxes, text boxes, and menu items. Capture and restore prior focus across modal confirmation dialogs (initially focusing Cancel on open) and recover orphaned focus after page navigation. Support non-conflicting keyboard/Steam-Input shortcuts (`Escape`/`BrowserBack`/`Alt+Left` for Back/collapse/nav focus, `Ctrl+PageUp`/`Ctrl+PageDown` for top-level tab switching, respecting focused text inputs, open combo popups, and `navigationFlush`). Provide an optional direct native gamepad input layer (`IGamepadSource`: Windows XInput / Linux `/dev/input/js*`, toggleable via `AppSettings.EnableDirectGamepad`, defaulting off under Steam Deck/Gaming Mode Steam Input to avoid double-firing) with deadzone, repeat cadence, neutral-return latch on focus loss/disconnect, and strict active-window and active-modal lifecycle gating so background windows never consume gamepad input while a game runs.
- **Windows MSI discoverability & real app icon:** Ship a multi-resolution Wabi-Sabi `.ico` (`packaging/assets/dlsite-client.ico`) and 256×256 `.png` (`packaging/assets/dlsite-client.png`). Set `<ApplicationIcon>` for the Windows `net11.0-windows` build, copy the real PNG into the Linux AppImage (`scripts/publish-appimage.sh`), and configure `packaging/windows/Product.wxs` with `Manufacturer="Phil Lui"`, `<Icon Id="AppIcon.ico" .../>`, `ARPPRODUCTICON="AppIcon.ico"`, `ARPNOMODIFY="1"`, `ARPURLINFOABOUT`, and icon-linked Start Menu/Desktop shortcuts while preserving silent `/fa` repair and user-data retention. Verify these ARP properties and icon records in `scripts/test-msi.ps1` and contract tests.
- **Passive GitHub Releases app update check:** Check `https://api.github.com/repos/phillui-37/dlsite-client/releases/latest` over a dedicated cookie-free HTTP client (`github-updates`, bounded overall 10 s deadline across redirects and body reads, response limit 256 KiB, no DLsite credentials, HTTPS-only redirects within `api.github.com`), ignoring drafts, prerelease flags, and prerelease SemVer tags, and comparing strict SemVer 2.0 (including build-metadata validation) against the installed app version. Validate release `html_url` strictly against `https://github.com/phillui-37/dlsite-client/releases/` (falling back to the canonical releases URL). Never auto-download or execute binaries. Expose `AppSettings.CheckAppUpdates` (default `true`) and a manual Check button in `SettingsView`, run the passive check at most once per session after startup when enabled, suppress late passive results if disabled in-flight, and show a dismissible banner in `MainView` (dismissal keyed by release version tag).

## macOS (Apple Silicon)

- Use standard macOS user directories (`~/Library/Application Support/DlsiteClient` for app data/library, `~/Library/Caches/DlsiteClient` for cache, `~/Library/Logs/DlsiteClient` for logs).
- Store session secrets strictly in the macOS Keychain via `/usr/bin/security` (service `dlsite-client`), delivering secret payloads over stdin (`security -i` hex `-X`, never via CLI argv) and returning a localized error (`auth.keychainUnavailable`) without plaintext fallback if the Keychain is locked or unavailable.
- Open URLs, folders, and OS-default media through `/usr/bin/open` (`MacShell`), observing helper exit status up to five seconds. External media app settings accept both macOS `.app` bundles (`open -a <bundle> <target>`) and executable binaries (`faccessat` `X_OK`), never falling back silently on invalid paths.
- Register the `dlsite-client://play/{workno}` URL scheme via `DLsite Client.app/Contents/Info.plist` (`CFBundleURLTypes`). Manage login autostart via per-user LaunchAgent plist `~/Library/LaunchAgents/com.phillui.dlsite-client.plist`.
- Discover native macOS `.app` bundles (without descending into internal bundle helpers), executable Mach-O/script binaries, and Windows `.exe` files in install folders. Launch `.app` bundles via `/usr/bin/open -W -a` and native binaries directly with Japan locale env vars when enabled; launch Windows `.exe` works via user-configured or auto-discovered Wine / CrossOver / Whisky with per-install `WINEPREFIX` under `~/Library/Application Support/DlsiteClient/compatdata/<hash>/wine`, reporting a localized missing-runner error when none is available.
- Support Add to Steam via `~/Library/Application Support/Steam/userdata` and detect `steam_osx` alongside `steam`/`steamwebhelper`. Keep `MacGamepadSource` as a safe no-op while Avalonia `XYFocus` and keyboard shortcuts work natively.
- Keep Nest import strictly Windows-only (macOS excludes `NestImportPrompt.fs` and `DlsiteClient.Platform.Windows` at compile time).
- Ship an ad-hoc signed Apple Silicon (`osx-arm64`) `.app` bundle wrapped as `DlsiteClient-<version>-macos-arm64.dmg` with generated `.icns` icon and bundled SHA-256-verified official 7-Zip `26.06` (`tools/7zz` + `License.txt`), resolved ahead of `PATH`/Homebrew.
