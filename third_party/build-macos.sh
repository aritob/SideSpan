#!/usr/bin/env bash
set -euo pipefail

# Offline static build of OpenSSL 3.x LTS + customized ENet + moonlight-common-c for macOS 13 x86_64.
# All intermediates live in ~/sidespan-deps/build; outputs install to ~/sidespan-deps/macos-x86_64
# so repeated sync-to-mac.ps1 runs never wipe compiled libraries.

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
REPO_SRC="$SCRIPT_DIR/moonlight-common-c"

TOOLS_DIR="${TOOLS_DIR:-$HOME/sidespan-tools}"
DEPS_ROOT="${DEPS_ROOT:-$HOME/sidespan-deps}"
BUILD_DIR="$DEPS_ROOT/build"
PREFIX="$DEPS_ROOT/macos-x86_64"
CMAKE_BIN="${CMAKE_BIN:-$TOOLS_DIR/cmake/CMake.app/Contents/bin/cmake}"
OPENSSL_TAR="${OPENSSL_TAR:-$(ls "$TOOLS_DIR/src"/openssl-3.*.tar.gz 2>/dev/null | head -n 1 || true)}"

export MACOSX_DEPLOYMENT_TARGET=13.0
NCPU="$(sysctl -n hw.ncpu)"
CLEAN=0

for arg in "$@"; do
  case "$arg" in
    --clean) CLEAN=1 ;;
    *) echo "Unknown arg: $arg" >&2; exit 2 ;;
  esac
done

if [ ! -x "$CMAKE_BIN" ]; then
  echo "ERROR: cmake not found at $CMAKE_BIN. Run scripts/provision-mac-tools.ps1 first." >&2
  exit 1
fi
if [ -z "$OPENSSL_TAR" ] || [ ! -f "$OPENSSL_TAR" ]; then
  echo "ERROR: OpenSSL 3.x tarball not found under $TOOLS_DIR/src/" >&2
  exit 1
fi
if [ ! -f "$REPO_SRC/CMakeLists.txt" ] || [ ! -f "$REPO_SRC/enet/CMakeLists.txt" ]; then
  echo "ERROR: moonlight-common-c or its enet submodule missing at $REPO_SRC" >&2
  exit 1
fi

if [ "$CLEAN" -eq 1 ]; then
  echo "=== Cleaning $BUILD_DIR and $PREFIX ==="
  rm -rf "$BUILD_DIR" "$PREFIX"
fi

mkdir -p "$BUILD_DIR" "$PREFIX/include" "$PREFIX/lib"

# 1. Static OpenSSL 3.x LTS
if [ ! -f "$PREFIX/lib/libcrypto.a" ] || [ ! -f "$PREFIX/lib/libssl.a" ]; then
  echo "=== Building OpenSSL 3.x static (darwin64-x86_64-cc, -j$NCPU) ==="
  OSSL_SRC="$BUILD_DIR/openssl-src"
  rm -rf "$OSSL_SRC"
  mkdir -p "$OSSL_SRC"
  tar -xzf "$OPENSSL_TAR" -C "$OSSL_SRC" --strip-components=1
  (
    cd "$OSSL_SRC"
    ./Configure darwin64-x86_64-cc no-shared no-tests no-docs no-ui-console \
      --prefix="$PREFIX" --openssldir="$PREFIX/ssl"
    make -j"$NCPU"
    make install_sw
  )
else
  echo "=== Skipping OpenSSL (already built at $PREFIX/lib) ==="
fi

# 2. CMake static build: moonlight-common-c + customized enet submodule
echo "=== Building moonlight-common-c + customized enet static ==="
MC_BUILD="$BUILD_DIR/moonlight-common-c"
rm -rf "$MC_BUILD"

"$CMAKE_BIN" -S "$REPO_SRC" -B "$MC_BUILD" \
  -DCMAKE_BUILD_TYPE=Release \
  -DBUILD_SHARED_LIBS=OFF \
  -DCMAKE_OSX_ARCHITECTURES=x86_64 \
  -DCMAKE_OSX_DEPLOYMENT_TARGET=13.0 \
  -DCMAKE_C_FLAGS="-Wno-deprecated-declarations" \
  -DOPENSSL_ROOT_DIR="$PREFIX" \
  -DOPENSSL_USE_STATIC_LIBS=TRUE

"$CMAKE_BIN" --build "$MC_BUILD" --config Release -j"$NCPU"

cp -f "$MC_BUILD/libmoonlight-common-c.a" "$PREFIX/lib/"
cp -f "$MC_BUILD/enet/libenet.a" "$PREFIX/lib/"
cp -f "$REPO_SRC/src/Limelight.h" "$PREFIX/include/"

echo "=== Verifying static archives ==="
for lib in libcrypto.a libssl.a libenet.a libmoonlight-common-c.a; do
  full="$PREFIX/lib/$lib"
  [ -f "$full" ] || { echo "MISSING: $full" >&2; exit 1; }
  echo "--- $lib ($(ls -lh "$full" | awk '{print $5}')) ---"
  lipo -info "$full"
  file "$full" | head -n 1
done

echo "=== Key symbol checks ==="
nm -gU "$PREFIX/lib/libmoonlight-common-c.a" | grep -E " _(LiStartConnection|LiStopConnection|LiRequestIdrFrame)$" || { echo "Missing Limelight symbols!" >&2; exit 1; }
nm -gU "$PREFIX/lib/libenet.a" | grep -E " _enet_initialize$" || { echo "Missing enet_initialize!" >&2; exit 1; }
nm -gU "$PREFIX/lib/libcrypto.a" | grep -E " _EVP_CIPHER_CTX_new$" || { echo "Missing EVP_CIPHER_CTX_new!" >&2; exit 1; }

echo "=== Dynamic dependency sanity (static archives should have no Homebrew paths) ==="
strings "$PREFIX/lib/libmoonlight-common-c.a" "$PREFIX/lib/libenet.a" | grep -E "/opt/homebrew|/usr/local/opt" && { echo "WARNING: found brew path reference!"; } || echo "OK: no Homebrew paths"

echo "=== Installed outputs at $PREFIX ==="
ls -lh "$PREFIX/lib"
ls -lh "$PREFIX/include/Limelight.h"
echo "=== DONE ==="
