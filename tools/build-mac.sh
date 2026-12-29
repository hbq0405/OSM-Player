#!/bin/bash
# Build OSM-Player.app for macOS and zip it.
#   tools/build-mac.sh [--arch arm64|x86_64] [--version 0.2.15] [--out dist]
# Bundles the official mpv macOS build pinned in tools/mpv-macos.lock.json.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
ARCH="$(uname -m)"
VERSION=""
OUT="$ROOT/dist"

while [ $# -gt 0 ]; do
  case "$1" in
    --arch) ARCH="$2"; shift 2 ;;
    --version) VERSION="$2"; shift 2 ;;
    --out) OUT="$2"; shift 2 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done
case "$ARCH" in arm64|x86_64) ;; *) echo "unsupported arch: $ARCH" >&2; exit 2 ;; esac
if [ -z "$VERSION" ]; then
  VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/src/OsmDesktop/OsmDesktop.csproj")"
fi

LOCK="$ROOT/tools/mpv-macos.lock.json"
MPV_URL="$(plutil -extract "$ARCH.url" raw -o - "$LOCK")"
MPV_SHA="$(plutil -extract "$ARCH.sha256" raw -o - "$LOCK")"
MIN_OS="$(plutil -extract minimumSystemVersion raw -o - "$LOCK")"

# 1. Fetch and verify mpv.
CACHE="$ROOT/tools/cache"
mkdir -p "$CACHE"
MPV_ZIP="$CACHE/$(basename "$MPV_URL")"
if [ ! -f "$MPV_ZIP" ] || [ "$(shasum -a 256 "$MPV_ZIP" | cut -d' ' -f1)" != "$MPV_SHA" ]; then
  curl -fL --retry 3 -o "$MPV_ZIP" "$MPV_URL"
fi
if [ "$(shasum -a 256 "$MPV_ZIP" | cut -d' ' -f1)" != "$MPV_SHA" ]; then
  echo "mpv sha256 mismatch" >&2; exit 1
fi
MPV_DIR="$CACHE/mpv-$ARCH"
rm -rf "$MPV_DIR" && mkdir -p "$MPV_DIR"
unzip -q "$MPV_ZIP" -d "$MPV_DIR"
tar -xzf "$MPV_DIR/mpv.tar.gz" -C "$MPV_DIR"

# 2. Build the menu-bar app.
swift build -c release --arch "$ARCH" --package-path "$ROOT/src/OsmMac"
BIN="$(swift build -c release --arch "$ARCH" --package-path "$ROOT/src/OsmMac" --show-bin-path)/OSMPlayer"

# 3. Assemble OSM-Player.app.
APP="$OUT/OSM-Player.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN" "$APP/Contents/MacOS/OSM-Player"
cp -R "$MPV_DIR/mpv.app" "$APP/Contents/Resources/mpv.app"
sips -s format icns "$ROOT/src/OsmDesktop/Assets/osm-reel.ico" --out "$APP/Contents/Resources/AppIcon.icns" >/dev/null
cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>OSM Player</string>
  <key>CFBundleDisplayName</key><string>OSM Player</string>
  <key>CFBundleIdentifier</key><string>io.github.hbq0405.osm-player</string>
  <key>CFBundleExecutable</key><string>OSM-Player</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>LSMinimumSystemVersion</key><string>$MIN_OS</string>
  <key>LSUIElement</key><true/>
  <key>NSHighResolutionCapable</key><true/>
  <!-- Blu-ray ISOs are read by the app itself; servers and CDN links may be plain HTTP. -->
  <key>NSAppTransportSecurity</key><dict><key>NSAllowsArbitraryLoads</key><true/></dict>
  <key>CFBundleURLTypes</key>
  <array>
    <dict>
      <key>CFBundleURLName</key><string>OSM Player Protocol</string>
      <key>CFBundleURLSchemes</key><array><string>osm-player</string></array>
    </dict>
  </array>
</dict>
</plist>
PLIST

# Ad-hoc signature (required to run on Apple Silicon); not notarized.
codesign --force --deep --sign - "$APP"

# 4. Zip.
ZIP="$OUT/OSM-Player-macos-$ARCH.zip"
rm -f "$ZIP"
(cd "$OUT" && ditto -c -k --keepParent OSM-Player.app "$(basename "$ZIP")")
(cd "$OUT" && shasum -a 256 "$(basename "$ZIP")" > "$(basename "$ZIP").sha256")
echo "built $ZIP"
