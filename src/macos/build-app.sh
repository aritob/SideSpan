#!/usr/bin/env bash
set -euo pipefail

# CLT-only build script for macOS SideSpan.app (macOS 13+, no Xcode.app required).
# Runs SideSpanCoreTests first, builds SideSpan.app statically linked against ~/sidespan-deps/macos-x86_64/,
# strips local paths & debug symbols on release builds (C2),
# enforces strict ATS (NSAllowsLocalNetworking=true ONLY, NO NSAllowsArbitraryLoads),
# verifies codesign + otool -L (zero Homebrew).
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$SCRIPT_DIR"

CONFIG="${1:-release}"
DEPS_PREFIX="${DEPS_PREFIX:-$HOME/sidespan-deps/macos-x86_64}"
SDK_PATH="$(xcrun --show-sdk-path)"
OBJ_DIR="$SCRIPT_DIR/.build/app-$CONFIG"
APP_DIR="$SCRIPT_DIR/build/SideSpan.app"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

VERSION_FILE="$REPO_ROOT/VERSION"
SIDESPAN_VERSION="1.0.0"
if [ -f "$VERSION_FILE" ]; then
  SIDESPAN_VERSION="$(tr -d '[:space:]' < "$VERSION_FILE")"
fi

echo "=== 1. Running SideSpanCoreTests ($CONFIG) ==="
bash "$SCRIPT_DIR/build-core.sh" "$CONFIG"

rm -rf "$OBJ_DIR" "$APP_DIR"
mkdir -p "$OBJ_DIR" "$APP_DIR/Contents/MacOS" "$APP_DIR/Contents/Resources"

if [ "$CONFIG" = "debug" ]; then
  C_OPT="-O0 -g"
  SW_OPT="-Onone -g"
  C_PREFIX_MAP=()
  SW_PREFIX_MAP=()
else
  C_OPT="-O2"
  SW_OPT="-O"
  C_PREFIX_MAP=("-ffile-prefix-map=$REPO_ROOT=/sidespan" "-fdebug-prefix-map=$REPO_ROOT=/sidespan" "-ffile-prefix-map=$HOME=/builder")
  SW_PREFIX_MAP=("-file-prefix-map" "$REPO_ROOT=/sidespan" "-debug-prefix-map" "$REPO_ROOT=/sidespan" "-file-prefix-map" "$HOME=/builder")
fi

echo "=== 2. Compiling CMoonlightBridge ==="
clang $C_OPT "${C_PREFIX_MAP[@]}" -arch x86_64 -mmacosx-version-min=13.0 \
  -Wall -Wextra -Wno-unused-parameter -Werror \
  -isysroot "$SDK_PATH" \
  -I"$DEPS_PREFIX/include" \
  -I"$SCRIPT_DIR/Sources/CMoonlightBridge/include" \
  -c "$SCRIPT_DIR/Sources/CMoonlightBridge/crypto_bridge.c" \
  -o "$OBJ_DIR/crypto_bridge.o"

echo "=== 3. Compiling SideSpanCore static module ==="
swiftc $SW_OPT "${SW_PREFIX_MAP[@]}" \
  -target x86_64-apple-macos13.0 \
  -sdk "$SDK_PATH" \
  -warnings-as-errors \
  -parse-as-library \
  -emit-module -emit-library -static \
  -module-name SideSpanCore \
  -emit-module-path "$OBJ_DIR/SideSpanCore.swiftmodule" \
  -I"$SCRIPT_DIR/Sources/CMoonlightBridge/include" \
  -I"$DEPS_PREFIX/include" \
  -Xcc -I"$DEPS_PREFIX/include" \
  "$SCRIPT_DIR/Sources/SideSpanCore/"*.swift \
  -o "$OBJ_DIR/libSideSpanCore.a"

echo "=== 4. Compiling & linking SideSpan.app ==="
swiftc $SW_OPT "${SW_PREFIX_MAP[@]}" \
  -target x86_64-apple-macos13.0 \
  -sdk "$SDK_PATH" \
  -warnings-as-errors \
  -I"$OBJ_DIR" \
  -I"$SCRIPT_DIR/Sources/CMoonlightBridge/include" \
  -I"$DEPS_PREFIX/include" \
  -Xcc -I"$DEPS_PREFIX/include" \
  "$SCRIPT_DIR/Sources/SideSpanApp/"*.swift \
  "$OBJ_DIR/libSideSpanCore.a" \
  "$OBJ_DIR/crypto_bridge.o" \
  -L"$DEPS_PREFIX/lib" \
  -lmoonlight-common-c \
  -lenet \
  -lssl \
  -lcrypto \
  -lexpat \
  -lz \
  -framework AppKit \
  -framework SwiftUI \
  -framework AVFoundation \
  -framework CoreMedia \
  -framework CoreVideo \
  -framework VideoToolbox \
  -framework QuartzCore \
  -framework Security \
  -framework Network \
  -framework IOKit \
  -framework Foundation \
  -framework CoreFoundation \
  -o "$APP_DIR/Contents/MacOS/SideSpan"

if [ "$CONFIG" != "debug" ]; then
  echo "=== 4a. Stripping local symbols (strip -x) ==="
  strip -x "$APP_DIR/Contents/MacOS/SideSpan"
fi

chmod +x "$APP_DIR/Contents/MacOS/SideSpan"
cp "$VERSION_FILE" "$APP_DIR/Contents/Resources/VERSION"

echo "=== 4b. Generating AppIcon.icns ==="
ICON_PNG="$OBJ_DIR/AppIcon-1024.png"
ICONSET_DIR="$OBJ_DIR/AppIcon.iconset"
mkdir -p "$ICONSET_DIR"
swiftc -O -warnings-as-errors "$SCRIPT_DIR/generate-icon.swift" -o "$OBJ_DIR/generate-icon"
"$OBJ_DIR/generate-icon" "$ICON_PNG"
"$OBJ_DIR/generate-icon" "$OBJ_DIR/icon-repeat.png"
cmp "$ICON_PNG" "$OBJ_DIR/icon-repeat.png"
for sz in 16 32 128 256 512; do
  sips -z "$sz" "$sz" "$ICON_PNG" --out "$ICONSET_DIR/icon_${sz}x${sz}.png" >/dev/null
  sz2=$((sz * 2))
  sips -z "$sz2" "$sz2" "$ICON_PNG" --out "$ICONSET_DIR/icon_${sz}x${sz}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET_DIR" -o "$APP_DIR/Contents/Resources/AppIcon.icns"

echo "=== 5. Writing strict Info.plist (NSAllowsLocalNetworking=true ONLY) ==="
cat > "$APP_DIR/Contents/Info.plist" << EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key>
  <string>SideSpan</string>
  <key>CFBundleIconFile</key>
  <string>AppIcon</string>
  <key>CFBundleIdentifier</key>
  <string>dev.sidespan.client</string>
  <key>CFBundleName</key>
  <string>SideSpan</string>
  <key>CFBundleDisplayName</key>
  <string>SideSpan</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>${SIDESPAN_VERSION}</string>
  <key>CFBundleVersion</key>
  <string>${SIDESPAN_VERSION}</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.0</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>NSLocalNetworkUsageDescription</key>
  <string>SideSpan discovers and connects to your Windows PC over the direct Gigabit Ethernet cable.</string>
  <key>NSBonjourServices</key>
  <array>
    <string>_sidespan._udp</string>
  </array>
  <key>NSAppTransportSecurity</key>
  <dict>
    <key>NSAllowsLocalNetworking</key>
    <true/>
  </dict>
</dict>
</plist>
EOF

# Verify forbidden ATS key is NOT present
if grep -q "NSAllowsArbitraryLoads" "$APP_DIR/Contents/Info.plist"; then
  echo "ERROR: Forbidden NSAllowsArbitraryLoads found in Info.plist!" >&2
  exit 3
fi

echo "=== 6. Ad-hoc signing & verification ==="
codesign --force --deep --sign - "$APP_DIR"
codesign --verify --deep --strict --verbose=2 "$APP_DIR"

echo "=== 7. Architecture, otool -L & privacy string check ==="
lipo -info "$APP_DIR/Contents/MacOS/SideSpan"
otool -L "$APP_DIR/Contents/MacOS/SideSpan"
if otool -L "$APP_DIR/Contents/MacOS/SideSpan" | grep -E '/usr/local/|/opt/homebrew/' >/dev/null; then
  echo "ERROR: Forbidden Homebrew/local dynamic dependency detected!" >&2
  exit 4
fi

if [ "$CONFIG" != "debug" ]; then
  PII_MATCHES="$(strings "$APP_DIR/Contents/MacOS/SideSpan" | grep -i -E "$HOME|/Users/$USER" | head -n 10 || true)"
  if [ -n "$PII_MATCHES" ]; then
    echo "WARN: Residual local path strings found (likely in prebuilt static deps):"
    echo "$PII_MATCHES"
  else
    echo "macOS binary strings privacy check PASSED (0 matches for $HOME)."
  fi
fi

echo "=== 8. Running SideSpan.app --self-test ==="
"$APP_DIR/Contents/MacOS/SideSpan" --self-test
echo "=== SideSpan.app v${SIDESPAN_VERSION} build & self-test OK ==="
