# Packaging

## Windows

| Artifact | Script | Notes |
|----------|--------|-------|
| Native AOT folder | [`scripts/publish-aot.ps1`](../scripts/publish-aot.ps1) | Needs VS C++ / `vcvars64` |
| MSI wizard | [`scripts/publish-msi.ps1`](../scripts/publish-msi.ps1) | WiX 7 x64. Per-user (no UAC) or all users (UAC). Script passes `-acceptEula wix7` (OSMF). Start Menu + Desktop shortcuts |
| Dev build | [`scripts/build.ps1`](../scripts/build.ps1) | Managed Release build for `net11.0-windows` |

MSI source: [`packaging/windows/Product.wxs`](../packaging/windows/Product.wxs).

Install:

```powershell
.\scripts\publish-msi.ps1
msiexec /i artifacts\msi\DlsiteClient-<version>-win-x64.msi
```

The version is derived automatically from `<Version>` in [`src/DlsiteClient.App/DlsiteClient.App.fsproj`](../src/DlsiteClient.App/DlsiteClient.App.fsproj) and must match the numeric `Major.Minor.Patch` `Version` in [`packaging/windows/Product.wxs`](../packaging/windows/Product.wxs) (enforced by [`scripts/check-release-version.py`](../scripts/check-release-version.py)). `publish-msi.ps1` clears stale `DlsiteClient-*-win-x64.{msi,wixpdb}` files in `artifacts/msi/` before building.

The installer asks for the account scope. **Install for me** goes to `%LOCALAPPDATA%\Programs\DlsiteClient` and does not request UAC. **Install for all users** goes to `%ProgramFiles%\DlsiteClient` and requests UAC. A silent all-users install must already be elevated: `msiexec /i <msi> ALLUSERS=1`.

## Linux (M5)

- **AppImage** is the target distribution format (single file, no root).
- Script: [`scripts/publish-appimage.sh`](../scripts/publish-appimage.sh) — publishes `linux-x64` self-contained (or AOT when toolchain present), wraps with [`packaging/linux/AppRun`](../packaging/linux/AppRun) + desktop/icon metadata into `artifacts/appimage/DlsiteClient-<version>-linux-x64.AppImage` (version derived from `DlsiteClient.App.fsproj`), swapping atomically and cleaning other stale AppImage files.
- Runtime deps: Avalonia native deps; a desktop Secret Service (KWallet or GNOME Keyring) for credential storage; Proton or Wine to run Windows game EXEs.
- Protocol: `dlsite-client://play/{workno}` via user `.desktop` + `xdg-mime`.
- Tracked under milestone M5 in [`MILESTONES.md`](MILESTONES.md).

## macOS (Apple Silicon)

- **DMG (`.app` bundle)** is the target distribution format (`osx-arm64`).
- Script: [`scripts/publish-macos.sh`](../scripts/publish-macos.sh) — publishes `osx-arm64` self-contained single-file (`net11.0`, trimmed, native `.dylib`s alongside `DlsiteClient.App` so `Contents/MacOS/` holds only Mach-O binaries), bundles official 7-Zip `26.06` (`7z2606-mac.tar.xz`, SHA-256 verified, `Contents/MacOS/7zz` + `Contents/Resources/7zip-License.txt`), places `locales/` and `dlsite-client.icns` (generated from `packaging/assets/dlsite-client.png` via `sips` + `iconutil`) in `Contents/Resources/`, writes `Info.plist` (with `dlsite-client://` URL scheme), ad-hoc signs bottom-up with `codesign` (`codesign --verify --deep --strict`), and wraps `artifacts/macos/DlsiteClient-<version>-macos-arm64.dmg` with an `/Applications` drag link via `hdiutil`.
- Runtime deps: macOS Keychain for credential storage; native macOS apps and OS default media handlers work out of the box; Wine / CrossOver / Whisky is optional for Windows `.exe` works.
- Note: builds are ad-hoc signed (not notarized with Apple Developer ID). On first launch after downloading from GitHub Releases, clear quarantine (`xattr -dr com.apple.quarantine "/Applications/DLsite Client.app"`) or allow in System Settings → Privacy & Security.

## AOT crash note (fixed 2026-10-15)

Double-click with “no window” was **not** a hang — Native AOT crashed on F# `sprintf` (`PrintfImpl` reflection). Use `DlsiteClient.App.Fmt` / `String.Format` only in F# UI.

## Installer and update checks (2026-10-16)

- MSI uses the standard WiX InstallDir wizard with a scope page. Welcome, license, destination, confirmation, progress, completion, cancellation, repair, and removal use WiX dialogs.
- MSI sets `Manufacturer="Phil Lui"`, `ARPPRODUCTICON="AppIcon.ico"` (from `packaging/assets/dlsite-client.ico`), `ARPURLINFOABOUT="https://github.com/phillui-37/dlsite-client"`, inherits `ARPNOMODIFY="1"` from `WixUI_InstallDir` (do not redeclare `<Property Id="ARPNOMODIFY" .../>` in `Product.wxs`, which causes WiX error `WIX0091`), and links `AppIcon.ico` to Start Menu and Desktop shortcuts. The Windows executable embeds `packaging/assets/dlsite-client.ico` via `<ApplicationIcon>`, and the Linux AppImage copies `packaging/assets/dlsite-client.png` (256×256) as `dlsite-client.png`.
- MSI upgrades use transactional removal (`afterInstallInitialize`). The build no longer modifies MSI SummaryInformation. The previous UAC flag patch caused Windows Installer to ignore `MSIINSTALLPERUSER`.
- MSI publishing rebuilds the AOT payload by default. `-SkipPublish` reuses an already verified payload.
- MSI includes `tools/7z.exe`, `tools/7z.dll`, and the 7-Zip license. Building requires a local 7-Zip install. The AppImage script bundles the official static Linux decoder (26.06) with its published SHA-256 and license.
- Run `dotnet run --project tests/DlsiteClient.RegressionTests -c Release` for install integrity, cancellation, queue and platform checks. No account or game library is needed.
- Run `scripts/test-msi.ps1` to test install, repair, removal, payload and user-data retention in `artifacts/msi-test-install`. An elevated PowerShell is needed to test the all-user path. Without it, the script checks that a silent all-user install is refused.
- A 0.1.0 test baseline upgraded to 0.1.1 successfully. The previous registration was removed and a test save remained.

## Update backups

The previous install is retained under `{parent of install}/.dlsite-client/backups/{transaction id}`. The adjacent `.origin.txt` records the original path. Update and cache cleanup never remove these backups. Files absent from the new archive and known save files are copied into staging; all original files, including conflicts, remain in the backup. This uses additional disk space. If power fails between directory renames, the backup remains available for manual recovery.

### Linux runtime build

Build the AppImage on Ubuntu 24.04 amd64. Install `libwebkit2gtk-4.1-0 glib-networking gstreamer1.0-plugins-base libglib2.0-bin libsecret-tools dbus-bin libegl-mesa0 libgl1-mesa-dri desktop-file-utils python3 curl file squashfs-tools xz-utils` first. The build uses `xz` to unpack the 7-Zip distribution. Use `scripts/publish-appimage.sh`; use `--skip-publish` only with an existing verified Linux publish folder. If `appimagetool` is missing from `PATH`, the script downloads version 1.9.1 and verifies its SHA-256 before extraction.

`scripts/bundle-webkit.py` includes WebKit helpers, dependency closure, GIO TLS modules, GTK input modules, image loaders, schemas, resources and package copyright files. It excludes glibc and host GPU drivers. A separate Mesa software renderer is selected only when no DRM render node exists. The bundled Secret Service wrapper can activate KDE Secret Service compatibility support. It relocates compiled WebKit helper paths and keeps the AppDir as the app working directory. `AppRun` makes mount-specific GTK caches and records host environment values. Linux game and desktop-tool launches restore those values. Source-package versions and the relocation script are included under `usr/share/licenses/webkit-runtime`.

The runtime baseline is Ubuntu 24.04, not a promise of compatibility with older Linux releases. SteamOS runtime checks are in `docs/STEAMOS.md`.

## GitHub Actions on self-hosted `ai-infra` runners

The `Local CI and release` workflow (`.github/workflows/ci.yml`) runs entirely on the self-hosted `ai-infra` runners (zero GitHub-hosted minutes) on `main` / `codex/release-*` pushes, `v*` tags, and manual `workflow_dispatch`. Because the repository is public, `pull_request` events from forks or unmerged branches do not execute on self-hosted runners.

All .NET build/test jobs provision the SDK pinned in `global.json` under `${{ runner.temp }}/dotnet`. GitHub runner credentials and host unit files stay outside this repository.

1. **Version gate (`verify-version`, `[self-hosted, Linux, X64, xps, linux-x64, dlsite-appimage]`)**: Runs `scripts/check-release-version.py` on the XPS runner before any build starts. Validates strict SemVer in `DlsiteClient.App.fsproj`, Windows Installer numeric core parity (`0..255.0..255.0..65535`) in `Product.wxs`, and—on `refs/tags/v*`—exact equality between the tag and `<Version>`. Exports `app_version`, `msi_version`, `is_prerelease`, `msi_filename`, `appimage_filename`, and `dmg_filename` to downstream jobs.
2. **Windows (`[self-hosted, Windows, X64, dlsite-build]`)**: Runs on the Windows workstation (`D:/actions-runner/dlsite-client`, started at account sign-in). Executes `lint_contract_tests.py`, `sdk_contract_tests.py`, `script_contract_tests.py`, `DlsiteClient.RegressionTests`, `DlsiteClient.LibraryUiTests`, `scripts/publish-msi.ps1` (Native AOT + WiX 7 MSI), and `scripts/test-msi.ps1 -SkipIfInstalled` (verifying `ProductVersion` and ARP metadata), then uploads the exact versioned MSI (`windows-msi`) and `installer-check-logs` with 14-day retention.
3. **Linux (`[self-hosted, Linux, X64, xps, linux-x64, dlsite-appimage]`)**: Runs on the XPS 15 Linux host (`xps-dlsite-client`, `systemd --user` unit `gh-runner-dlsite-client.service`). Executes inside rootless Podman image `localhost/ci-dlsite-ubuntu2404:latest` (`ubuntu:24.04` with WebKitGTK 4.1, `7zip`, `xdg-utils`, `squashfs-tools`, and packaging dependencies) with `--userns=keep-id`, `/opt/dotnet:ro`, and persistent `dlsite-nuget-cache` volume. Runs all contract checks, `DlsiteClient.RegressionTests`, `DlsiteClient.LibraryUiTests`, `scripts/publish-appimage.sh`, and AppImage extraction/locale/WebKit verification in `/tmp/appimage-check`, then uploads the exact versioned AppImage (`linux-appimage`) with 14-day retention. SteamOS Gaming Mode validation remains a separate hardware check (`docs/STEAMOS.md`).
4. **macOS (`[self-hosted, macOS, ARM64, mbp, macos-arm64]`)**: Runs on the MacBook Pro (`mbp-dlsite-client`, system `LaunchDaemon` `com.phil.gh-runner.dlsite-client`). Uses Homebrew `7zz` (`/opt/homebrew/bin`) alongside the `global.json` SDK to run contract checks, `DlsiteClient.RegressionTests`, `DlsiteClient.LibraryUiTests`, `scripts/publish-macos.sh` (`.app` + ad-hoc `codesign` + `.dmg`), and DMG/bundle verification, then uploads the exact versioned DMG (`macos-dmg`) with 14-day retention. Can be skipped on manual `workflow_dispatch` via `skip_macos=true`.
5. **Release (`tags: v*`, `[self-hosted, Windows, X64, dlsite-build]`)**: Depends on `[verify-version, windows, linux, macos]`. Wipes `release-assets/` before downloading `windows-msi`, `linux-appimage`, and `macos-dmg`, verifies the exact three expected non-empty binaries, writes a sorted UTF-8 (no BOM) LF `SHA256SUMS.txt` compatible with Linux/macOS `sha256sum -c`, and publishes via `gh release`:
   - Tags containing a SemVer prerelease suffix (e.g. `v1.0.0-rc.1`) pass `--prerelease` so `/releases/latest` and `AppUpdateService` ignore release candidates.
   - If a draft release already exists for the tag (for curated release notes), assets are uploaded to the draft with `--clobber` without auto-publishing.
   - If a non-draft release already exists for the tag, the job fails rather than mutating published release assets.
   - Cleans `release-assets/` in an `always()` step afterward.

### Cutting a release (e.g. `v1.0.0`)

1. Bump `<Version>` in `src/DlsiteClient.App/DlsiteClient.App.fsproj` and numeric `Version` in `packaging/windows/Product.wxs` (run `python scripts/check-release-version.py --tag v1.0.0` locally to confirm).
2. Merge via PR and wait for the `main` CI run on all `ai-infra` runners to pass; download `windows-msi`, `linux-appimage`, and `macos-dmg` artifacts from that run for real-hardware verification.
3. Once real-hardware checks pass, push the annotated/signed tag `v1.0.0` (or pre-create a draft `v1.0.0` release with curated notes, then push tag `v1.0.0`) to trigger the `release` job.

MSI checks enumerate the package's entire UpgradeCode family before installation. Manual execution refuses a host with a related installed or advertised product. CI uses `-SkipIfInstalled` and records a notice instead of upgrading a personal installation. Use a clean account or VM to run maintenance checks in that case. The initial release validation on this PC ran the maintenance checks with no related product installed.
