#!/usr/bin/env bash
set -euo pipefail

# CLT-only build script for macOS SideSpanCore & SideSpanCoreTests (macOS 13+, no Xcode.app required).
# Statically links ~/sidespan-deps/macos-x86_64/ (zero Homebrew dynamic dependencies).
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$SCRIPT_DIR"

CONFIG="${1:-release}"
DEPS_PREFIX="${DEPS_PREFIX:-$HOME/sidespan-deps/macos-x86_64}"
SDK_PATH="$(xcrun --show-sdk-path)"
BUILD_DIR="$SCRIPT_DIR/.build/clt-$CONFIG"
OUT_BIN="$BUILD_DIR/SideSpanCoreTests"

VERSION_FILE="$SCRIPT_DIR/../../VERSION"
SIDESPAN_VERSION="0.0.0"
if [ -f "$VERSION_FILE" ]; then
  SIDESPAN_VERSION="$(tr -d '[:space:]' < "$VERSION_FILE")"
fi

if [ ! -f "$DEPS_PREFIX/lib/libmoonlight-common-c.a" ] || [ ! -f "$DEPS_PREFIX/lib/libcrypto.a" ]; then
  echo "ERROR: Static deps missing under $DEPS_PREFIX. Run third_party/build-macos.sh first." >&2
  exit 1
fi

rm -rf "$BUILD_DIR"
mkdir -p "$BUILD_DIR"

if [ "$CONFIG" = "debug" ]; then
  C_OPT="-O0 -g"
  SW_OPT="-Onone -g"
else
  C_OPT="-O2"
  SW_OPT="-O"
fi

echo "=== Building SideSpanCore v${SIDESPAN_VERSION} ($CONFIG) ==="
echo "=== 1. Compiling CMoonlightBridge (OpenSSL 3.5 + Limelight) ==="
clang $C_OPT -arch x86_64 -mmacosx-version-min=13.0 \
  -Wall -Wextra -Wno-unused-parameter -Werror \
  -isysroot "$SDK_PATH" \
  -I"$DEPS_PREFIX/include" \
  -I"$SCRIPT_DIR/Sources/CMoonlightBridge/include" \
  -c "$SCRIPT_DIR/Sources/CMoonlightBridge/crypto_bridge.c" \
  -o "$BUILD_DIR/crypto_bridge.o"

echo "=== 2. Compiling SideSpanCore + SideSpanCoreTests via swiftc ==="
swiftc $SW_OPT \
  -target x86_64-apple-macos13.0 \
  -sdk "$SDK_PATH" \
  -warnings-as-errors \
  -I"$SCRIPT_DIR/Sources/CMoonlightBridge/include" \
  -I"$DEPS_PREFIX/include" \
  -Xcc -I"$DEPS_PREFIX/include" \
  "$SCRIPT_DIR/Sources/SideSpanCore/"*.swift \
  "$SCRIPT_DIR/Tests/SideSpanCoreTests/"*.swift \
  "$BUILD_DIR/crypto_bridge.o" \
  -L"$DEPS_PREFIX/lib" \
  -lmoonlight-common-c \
  -lenet \
  -lssl \
  -lcrypto \
  -lexpat \
  -lz \
  -framework AppKit \
  -framework AVFoundation \
  -framework CoreMedia \
  -framework CoreVideo \
  -framework VideoToolbox \
  -framework QuartzCore \
  -framework Security \
  -framework Network \
  -framework Foundation \
  -framework CoreFoundation \
  -o "$OUT_BIN"

echo "=== 3. Checking binary architecture & dynamic library hygiene ==="
lipo -info "$OUT_BIN"
otool -L "$OUT_BIN"

if otool -L "$OUT_BIN" | grep -E '/usr/local/|/opt/homebrew/' >/dev/null; then
  echo "ERROR: Forbidden Homebrew/local dynamic dependency detected!" >&2
  exit 2
fi

echo "=== 4. Running SideSpanCoreTests ==="
SIDESPAN_VERSION_FILE="$VERSION_FILE" "$OUT_BIN"
