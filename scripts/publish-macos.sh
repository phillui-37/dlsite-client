#!/usr/bin/env bash
# Publish an osx-arm64 self-contained bundle and wrap it as a signed .app + .dmg.
# Build on macOS ARM64 with the .NET SDK specified in global.json.
# Usage: ./scripts/publish-macos.sh [--skip-publish]
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="${ROOT}/artifacts/osx-arm64"
STAGE_ROOT="${ROOT}/artifacts/macos"
APP_BUNDLE="${STAGE_ROOT}/DLsite Client.app"
DMG_STAGE="${STAGE_ROOT}/dmg-stage"
ICONSET_DIR="${STAGE_ROOT}/dlsite-client.iconset"
TFM="net11.0"
RID="osx-arm64"
SKIP_PUBLISH=false

for arg in "$@"; do
  case "$arg" in
    --skip-publish) SKIP_PUBLISH=true ;;
    *) echo "Unknown argument: $arg" >&2; exit 2 ;;
  esac
done

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "scripts/publish-macos.sh must run on macOS (Darwin)." >&2
  exit 1
fi

APP_VERSION="$(python3 "${ROOT}/scripts/check-release-version.py" --print-version)"
BUNDLE_VERSION="$(python3 "${ROOT}/scripts/check-release-version.py" --print-core-version)"
OUT_DMG="${STAGE_ROOT}/DlsiteClient-${APP_VERSION}-macos-arm64.dmg"
TEMP_DMG="${STAGE_ROOT}/.DlsiteClient-${APP_VERSION}-macos-arm64.new.dmg"

trap 'rm -rf "${TEMP_DMG}" "${DMG_STAGE}" "${ICONSET_DIR}"' EXIT

echo "==> Publish ${RID} (${TFM}, version=${APP_VERSION})"
if [[ "${SKIP_PUBLISH}" != "true" ]]; then
  rm -rf "${OUT}"
  mkdir -p "${OUT}"
  (cd "${ROOT}" && dotnet publish "${ROOT}/src/DlsiteClient.App/DlsiteClient.App.fsproj" \
    -c Release \
    -f "${TFM}" \
    -r "${RID}" \
    --self-contained true \
    -p:PublishAot=false \
    -p:PublishTrimmed=true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=false \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    -o "${OUT}")
fi
test -f "${OUT}/DlsiteClient.App"

echo "==> Stage ${APP_BUNDLE}"
rm -rf "${APP_BUNDLE}" "${DMG_STAGE}" "${ICONSET_DIR}"
mkdir -p "${APP_BUNDLE}/Contents/MacOS" "${APP_BUNDLE}/Contents/Resources/locales"
cp "${OUT}/DlsiteClient.App" "${APP_BUNDLE}/Contents/MacOS/DlsiteClient.App"
chmod +x "${APP_BUNDLE}/Contents/MacOS/DlsiteClient.App"
while IFS= read -r -d '' dylib; do
  cp -a "${dylib}" "${APP_BUNDLE}/Contents/MacOS/"
done < <(find "${OUT}" -maxdepth 1 -type f -name '*.dylib' -print0)
cp -a "${OUT}/locales/." "${APP_BUNDLE}/Contents/Resources/locales/"
cp "${ROOT}/packaging/assets/dlsite-client.png" "${APP_BUNDLE}/Contents/Resources/dlsite-client.png"

# Bundle the official universal macOS 7-Zip binary so archive extraction works without Homebrew.
SEVEN_VERSION="26.06"
SEVEN_DIR="${ROOT}/artifacts/7zip-macos/${SEVEN_VERSION}"
mkdir -p "${SEVEN_DIR}"
SEVEN_ARCHIVE="${SEVEN_DIR}/7z${SEVEN_VERSION/./}-mac.tar.xz"
if [[ ! -f "${SEVEN_ARCHIVE}" ]]; then
  curl --fail --location --retry 2 \
    "https://github.com/ip7z/7zip/releases/download/${SEVEN_VERSION}/${SEVEN_ARCHIVE##*/}" \
    -o "${SEVEN_ARCHIVE}"
fi
echo "b6f17920b4240940461dac8ef4009891881ac44d2a5ead625ede2ec8472185dd  ${SEVEN_ARCHIVE}" | shasum -a 256 -c -s
tar -xf "${SEVEN_ARCHIVE}" -C "${SEVEN_DIR}"
cp "${SEVEN_DIR}/7zz" "${APP_BUNDLE}/Contents/MacOS/7zz"
chmod +x "${APP_BUNDLE}/Contents/MacOS/7zz"
cp "${SEVEN_DIR}/License.txt" "${APP_BUNDLE}/Contents/Resources/7zip-License.txt"

echo "==> Build application icon (.icns)"
mkdir -p "${ICONSET_DIR}"
SRC_PNG="${ROOT}/packaging/assets/dlsite-client.png"
sips -z 16 16   "${SRC_PNG}" --out "${ICONSET_DIR}/icon_16x16.png" >/dev/null
sips -z 32 32   "${SRC_PNG}" --out "${ICONSET_DIR}/icon_16x16@2x.png" >/dev/null
sips -z 32 32   "${SRC_PNG}" --out "${ICONSET_DIR}/icon_32x32.png" >/dev/null
sips -z 64 64   "${SRC_PNG}" --out "${ICONSET_DIR}/icon_32x32@2x.png" >/dev/null
sips -z 128 128 "${SRC_PNG}" --out "${ICONSET_DIR}/icon_128x128.png" >/dev/null
sips -z 256 256 "${SRC_PNG}" --out "${ICONSET_DIR}/icon_128x128@2x.png" >/dev/null
sips -z 256 256 "${SRC_PNG}" --out "${ICONSET_DIR}/icon_256x256.png" >/dev/null
sips -z 512 512 "${SRC_PNG}" --out "${ICONSET_DIR}/icon_256x256@2x.png" >/dev/null
iconutil -c icns "${ICONSET_DIR}" -o "${APP_BUNDLE}/Contents/Resources/dlsite-client.icns"

echo "==> Write Info.plist"
cat > "${APP_BUNDLE}/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDevelopmentRegion</key>
  <string>ja</string>
  <key>CFBundleDisplayName</key>
  <string>DLsite Client</string>
  <key>CFBundleExecutable</key>
  <string>DlsiteClient.App</string>
  <key>CFBundleIconFile</key>
  <string>dlsite-client</string>
  <key>CFBundleIdentifier</key>
  <string>com.phillui.dlsite-client</string>
  <key>CFBundleInfoDictionaryVersion</key>
  <string>6.0</string>
  <key>CFBundleName</key>
  <string>DLsite Client</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>${APP_VERSION}</string>
  <key>CFBundleVersion</key>
  <string>${BUNDLE_VERSION}</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.0</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>CFBundleURLTypes</key>
  <array>
    <dict>
      <key>CFBundleURLName</key>
      <string>com.phillui.dlsite-client.protocol</string>
      <key>CFBundleURLSchemes</key>
      <array>
        <string>dlsite-client</string>
      </array>
    </dict>
  </array>
</dict>
</plist>
EOF
plutil -lint "${APP_BUNDLE}/Contents/Info.plist" >/dev/null

echo "==> Ad-hoc sign bundle"
xattr -cr "${APP_BUNDLE}"
while IFS= read -r -d '' bin; do
  if [[ "${bin}" == "${APP_BUNDLE}/Contents/MacOS/DlsiteClient.App" ]]; then
    continue
  fi
  if file -b "${bin}" | grep -q "Mach-O"; then
    codesign --force --sign - "${bin}"
  fi
done < <(find "${APP_BUNDLE}/Contents/MacOS" -type f -print0)
codesign --force --sign - "${APP_BUNDLE}/Contents/MacOS/DlsiteClient.App"
codesign --force --sign - "${APP_BUNDLE}"
codesign --verify --deep --strict "${APP_BUNDLE}"

echo "==> Build DMG: ${OUT_DMG}"
mkdir -p "${DMG_STAGE}"
cp -R "${APP_BUNDLE}" "${DMG_STAGE}/"
ln -s /Applications "${DMG_STAGE}/Applications"
rm -f "${TEMP_DMG}"
hdiutil create -volname "DLsite Client" -srcfolder "${DMG_STAGE}" -ov -format UDZO "${TEMP_DMG}" >/dev/null
hdiutil verify "${TEMP_DMG}" >/dev/null
mv -f "${TEMP_DMG}" "${OUT_DMG}"
find "${STAGE_ROOT}" -maxdepth 1 -type f -name 'DlsiteClient-*-macos-arm64.dmg' ! -name "$(basename "${OUT_DMG}")" -delete
echo "==> DMG ready: ${OUT_DMG}"
