# Roadmap — Beyond DLsite Nest

Post-M6 enhancement backlog. Each item is scoped as an independent slice to update `docs/REQUIREMENTS.md` / `docs/DECISIONS.md` first, implement, and verify before moving to the next.

## Status legend

- `planned` — approved direction, not started
- `in-progress` — actively being implemented
- `done` — implemented and verified

---

## Tier 1 — High-Impact Differentiators (Steam Deck & Core UX)

### R1. In-app confirmation dialog + Settings ergonomics (P1 debt) — `done`
- **Problem:** `LinuxShell.Confirm` silently returns `false` on SteamOS/Arch without `zenity`/`kdialog`, making Uninstall and Corrupt Redownload fail silently. Settings uses raw path textboxes (no folder picker), silent numeric clamping, and one shared debounce across unrelated fields.
- **Scope:**
  - Replace OS confirm dialogs with an in-app Avalonia modal confirm dialog (`Window.ShowDialog`) usable on Windows and Linux/SteamOS.
  - Add native folder pickers (`StorageProvider.OpenFolderPickerAsync`) for library, cache, and log directories.
  - Add per-field debounce and inline localized validation errors for concurrency / rate limit / proxy URL.
- **Verify:** Headless UI tests for confirm accept/cancel on uninstall + corrupt redownload, folder picker wiring, and invalid settings input retention.

### R2. Search by work ID (`RJ`/`BJ`/`VJ`) + Japanese kana collation — `done`
- **Problem:** Library search only matches `WorkName` and `MakerName` (typing an RJ code finds nothing), and sorting uses ordinal comparison instead of `ja-JP` kana collation.
- **Scope:**
  - Include `Workno` (and optionally cached tags) in `LibraryService.Query` search matching.
  - Collate title/maker sorting with `CultureInfo("ja-JP")` comparer; verify ICU data under Windows Native AOT (`TrimMode=partial`) before shipping.
- **Verify:** Core regression tests for RJ/BJ/VJ search and kana sort order; Windows Native AOT smoke check for ICU collation.

### R3. Per-game compatibility & launch profiles — `done`
- **Problem:** Only global `ProtonPath` and per-work soft `LANG=ja_JP.UTF-8` exist today. Different games require specific Proton builds, env overrides, or real Shift-JIS locale emulation on Windows.
- **Scope:**
  - Extend `works` table + `DetailView` launch card with per-work:
    - Linux Proton/Wine runner override (auto-discovered Steam Proton / GE-Proton list + custom path).
    - Custom launch arguments and environment variables (`PROTON_USE_WINED3D`, `WINEDLLOVERRIDES`, etc.). Gamescope command-prefix wrappers are outside R3.
    - Optional Windows **Locale Emulator (`LEProc.exe`)** path setting and per-work toggle (user-installed external tool; not bundled).
- **Verify:** Core launch-command tests for per-work runner/env/args and LEProc invocation; DetailView headless UI persistence tests.

### R4. One-click "Add to Steam" (Steam Deck Gaming Mode) — `done`
- **Problem:** Users must manually add non-Steam games and artwork in Desktop Mode to launch DLsite works from Steam Gaming Mode.
- **Scope:**
  - Update Steam's binary `shortcuts.vdf` while Steam is closed, using an account-local lock, VDF limits, backups, and atomic replacement with Unix mode preservation.
  - Fill vacant slots in `userdata/<id>/config/grid/`, using the cached bitmap if the original cover bytes were evicted.
  - Launch the persistent client with `--steam-launch dlsite-client://play/{workno}` and keep it alive until the tracked game exits.
- **Verified:** Isolated VDF, account selection, backup and artwork regressions passed. Headless Detail checks passed in Japanese and Traditional Chinese at 960 px. See [Milestones](MILESTONES.md) for counts and smoke-test coverage.

---

## Tier 2 — Personal Collection & Media Superpowers

### R5. Playtime tracking, last played, status & personal notes — `done`
- **Problem:** `LauncherService` already detects process start and exit (`Running` → `Idle`), but discards session duration; users have no way to track backlog status or store game-specific notes (patches, walkthroughs, unlock codes).
- **Scope:**
  - Persist `play_seconds`, `last_played_at`, `play_status` (`none | playing | completed | on_hold`), and `notes` in SQLite.
  - Add "Last Played" / "Playtime" sort options, custom collections/shelves, and a bounded notes editor on `DetailView`.
- **Verify:** Core session-duration accumulation tests via `IGameProcesses` fake; UI persistence and sort checks.

### R6. Smart external open for non-game works (keep ADR-006 no built-in Viewer) — `done`
- **Problem:** Audio/ASMR (`SOU`/`MUS`), Manga/CG (`MNG`/`ICG`), and Video (`MOV`) works currently show "Launch Game" / "No executable found" on `DetailView`.
- **Scope:**
  - Keep ADR-006 (no bundled media viewer), but adapt `DetailView` primary action by `MediaFilter` category.
  - Allow optional per-media external app paths in Settings (e.g., `mpv`, `foobar2000`, `NeeView`, `CDisplayEx`, `Okular`) with OS default open fallback.
- **Verify:** [R6 milestone](MILESTONES.md#r6-smart-external-open-for-non-game-works) records both managed builds, media resolution and launch regression checks, and Japanese and Traditional Chinese headless checks at 960 px.

### R7. Update backup manager & save-data sync export — `done`
- **Problem:** `.dlsite-client/backups` intentionally retains old versions forever, consuming disk space with no UI to inspect, restore, or prune; players moving between Windows PC and Steam Deck need portable save sync.
- **Scope:**
  - Add a Backup Manager section (per-work backup size/date, one-click Restore via `InstallStaging`, and Prune old backups).
  - Add one-click Save Snapshot / Export and optional Ludusavi custom-game YAML export for Syncthing/Rclone cross-device save sync.
- **Verified:** [R7 milestone](MILESTONES.md#r7-update-backup-manager-and-save-data-sync-export) records both managed builds, backup discovery/lock/restore/prune and save/Ludusavi export regression checks, and Japanese and Traditional Chinese headless checks at 960 px.

---

## Tier 3 — Ecosystem & Polish

### R8. Multi-account merging & unmanaged local folder import — `done`
- **Scope:** Support linking multiple DLsite accounts into one deduplicated catalog, and scanning unmanaged local `RJ*`/`BJ*`/`VJ*` folders hydrated from public `product.json` metadata.
- **Verified:** [R8 milestone](MILESTONES.md#r8-multi-account-merging-and-unmanaged-local-folder-import--2026-12-05) records both managed builds, multi-account ownership/sync/session/import/security regression checks, and Japanese and Traditional Chinese headless checks at 960 px.

### R9. Update changelogs, patch-conflict warnings, gamepad nav & MSI polish — `done`
- **Scope:**
  - Fetch revision history via `POST /{siteId}/product/revision/ajax` (`docs/API.md`) and warn before updating when mod/translation artifacts (`BepInEx`, `MelonLoader`, `patch.xp3`, etc.) exist in the install folder.
  - Full controller/gamepad focus navigation for Steam Deck Gaming Mode.
  - Windows MSI discoverability (`ARPPRODUCTICON` + `.ico`, `ARPNOMODIFY`, proper `Manufacturer` — see `ui-review/2026-10-22-pending.md`) and passive GitHub Releases app update check.
- **Verified:** [R9 milestone](MILESTONES.md#r9-update-changelogs-patch-conflict-warnings-gamepad-navigation-msi-discoverability--app-updates--2026-12-05) records 24/24 contract checks, both managed Release builds, 514/514 Core regression checks, and 589/589 headless UI checks across `ja` and `zh-TW` at 960 px.
