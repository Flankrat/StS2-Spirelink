#!/usr/bin/env bash
# Builds libsts2_gns.so (Steam P2P transport) for Android arm64 from pinned sources.
#
# Usage: native/steam-p2p/build-android.sh [--work DIR] [--out DIR] [--jobs N]
#   --work DIR   scratch folder for downloads and builds (default: ./build/steam-p2p)
#   --out DIR    where libsts2_gns.so is copied (default: android/libs/release/arm64-v8a)
#   --jobs N     parallel compile jobs (default: all cores)
#   --symbols DIR  also keep the unstripped library in DIR/<build id>/arm64-v8a/ (for Sentry)
#   --help       show this text
#
# Runs on Linux (or WSL). Needs: bash, curl, unzip, tar, git, cmake >= 3.24, ninja, make, perl,
# python3 and a host C/C++ compiler. Every download is checked against the SHA-256 pinned below,
# so the same inputs always give the same library.
#
# What it builds, in order:
#   1. Android NDK (download only).
#   2. protobuf 3.21.12 twice: for the build machine (protoc, used to generate code) and for
#      Android (linked into the library).
#   3. OpenSSL 3.5.x for Android (static), the crypto backend Valve's library uses.
#   4. Valve GameNetworkingSockets at a pinned commit, with one patch so Android lists its network
#      interfaces (upstream skips Android there, which breaks direct connections).
#   5. The sts2_gns wrapper (source/sts2_gns.cpp, from JesseChagas/StS2-Mobile, MIT) on top of it.
set -euo pipefail

NDK_VERSION="r28b"                 # same NDK as the rest of the APK (28.1.13356709)
NDK_SHA256="e9f2759862cecfd48c20bbb7d8cfedbb020f4d91b5f78d9a2fc106f7db3c27ed"
OPENSSL_VERSION="3.5.9"
OPENSSL_SHA256="603f5602e2eef00d77fbd429d34dcd5822bb301757a1bc9cdb24c670f1eb859a"
PROTOBUF_VERSION="3.21.12"
PROTOBUF_SHA256="4eab9b524aa5913c6fffb20b2a8abf5ef7f95a80bc0701f3a6dbb4c607f73460"
GNS_COMMIT="d534c19aa760df3fb75fd20db13ba1932b8a5463"
ANDROID_API=26
ABI="arm64-v8a"

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$HERE/../.." && pwd)"
WORK="$REPO/build/steam-p2p"
OUT="$REPO/android/libs/release/$ABI"
JOBS="$(nproc)"
SYMBOLS=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --work) WORK="$2"; shift 2 ;;
    --out) OUT="$2"; shift 2 ;;
    --jobs) JOBS="$2"; shift 2 ;;
    --symbols) SYMBOLS="$2"; shift 2 ;;
    --help|-h) sed -n '2,22p' "$0"; exit 0 ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

mkdir -p "$WORK/downloads"
log() { echo "[$(date +%H:%M:%S)] $*"; }

# Downloads a file once and checks its SHA-256. An empty pinned hash prints the actual one and
# stops, so a new version is never used unchecked.
fetch() {
  local url="$1" file="$2" sha="$3"
  local path="$WORK/downloads/$file"
  if [[ ! -f "$path" ]]; then
    log "Downloading $file"
    curl -fL --retry 3 -o "$path.part" "$url"
    mv "$path.part" "$path"
  fi
  local actual
  actual="$(sha256sum "$path" | cut -d' ' -f1)"
  if [[ -z "$sha" ]]; then
    echo "No pinned SHA-256 for $file. Actual: $actual  (pin it in $0 and run again)" >&2
    exit 3
  fi
  if [[ "$actual" != "$sha" ]]; then
    echo "SHA-256 mismatch for $file: expected $sha, got $actual" >&2
    exit 3
  fi
}

# 1. NDK
fetch "https://dl.google.com/android/repository/android-ndk-$NDK_VERSION-linux.zip" "android-ndk-$NDK_VERSION-linux.zip" "$NDK_SHA256"
NDK="$WORK/android-ndk-$NDK_VERSION"
if [[ ! -d "$NDK" ]]; then
  log "Unpacking NDK"
  unzip -q "$WORK/downloads/android-ndk-$NDK_VERSION-linux.zip" -d "$WORK"
fi
TOOLCHAIN_FILE="$NDK/build/cmake/android.toolchain.cmake"
NDK_BIN="$NDK/toolchains/llvm/prebuilt/linux-x86_64/bin"
ANDROID_CMAKE=(
  -DCMAKE_TOOLCHAIN_FILE="$TOOLCHAIN_FILE" -DANDROID_ABI="$ABI" -DANDROID_PLATFORM="android-$ANDROID_API"
  -DANDROID_STL=c++_static -DANDROID_SUPPORT_FLEXIBLE_PAGE_SIZES=ON -DCMAKE_BUILD_TYPE=Release
)

# 2. protobuf (host protoc + Android library)
fetch "https://github.com/protocolbuffers/protobuf/releases/download/v21.12/protobuf-cpp-$PROTOBUF_VERSION.tar.gz" "protobuf-cpp-$PROTOBUF_VERSION.tar.gz" "$PROTOBUF_SHA256"
PB_SRC="$WORK/protobuf-$PROTOBUF_VERSION"
[[ -d "$PB_SRC" ]] || tar -xzf "$WORK/downloads/protobuf-cpp-$PROTOBUF_VERSION.tar.gz" -C "$WORK"
if [[ ! -x "$WORK/host/bin/protoc" ]]; then
  log "Building host protoc"
  cmake -S "$PB_SRC" -B "$WORK/pb-host" -G Ninja -DCMAKE_BUILD_TYPE=Release -Dprotobuf_BUILD_TESTS=OFF \
    -DCMAKE_INSTALL_PREFIX="$WORK/host" > "$WORK/pb-host.log"
  cmake --build "$WORK/pb-host" -j "$JOBS" >> "$WORK/pb-host.log"
  cmake --install "$WORK/pb-host" >> "$WORK/pb-host.log"
fi
if [[ ! -f "$WORK/android/lib/libprotobuf.a" ]]; then
  log "Building protobuf for Android"
  cmake -S "$PB_SRC" -B "$WORK/pb-android" -G Ninja "${ANDROID_CMAKE[@]}" -Dprotobuf_BUILD_TESTS=OFF \
    -Dprotobuf_BUILD_PROTOC_BINARIES=OFF -DCMAKE_POSITION_INDEPENDENT_CODE=ON \
    -DCMAKE_INSTALL_PREFIX="$WORK/android" > "$WORK/pb-android.log"
  cmake --build "$WORK/pb-android" -j "$JOBS" >> "$WORK/pb-android.log"
  cmake --install "$WORK/pb-android" >> "$WORK/pb-android.log"
fi

# 3. OpenSSL for Android
fetch "https://github.com/openssl/openssl/releases/download/openssl-$OPENSSL_VERSION/openssl-$OPENSSL_VERSION.tar.gz" "openssl-$OPENSSL_VERSION.tar.gz" "$OPENSSL_SHA256"
if [[ ! -f "$WORK/android/lib/libcrypto.a" ]]; then
  log "Building OpenSSL for Android"
  rm -rf "$WORK/openssl-$OPENSSL_VERSION"
  tar -xzf "$WORK/downloads/openssl-$OPENSSL_VERSION.tar.gz" -C "$WORK"
  (
    cd "$WORK/openssl-$OPENSSL_VERSION"
    export ANDROID_NDK_ROOT="$NDK" PATH="$NDK_BIN:$PATH"
    ./Configure android-arm64 -D__ANDROID_API__=$ANDROID_API no-shared no-tests no-apps no-docs -fPIC \
      --prefix="$WORK/android" --libdir=lib > "$WORK/openssl.log"
    make -j "$JOBS" build_libs >> "$WORK/openssl.log"
    make install_dev >> "$WORK/openssl.log"
  )
fi

# 4. GameNetworkingSockets at the pinned commit, patched for Android interface listing
GNS="$WORK/GameNetworkingSockets"
if [[ ! -d "$GNS/.git" ]]; then
  log "Fetching GameNetworkingSockets $GNS_COMMIT"
  git init -q "$GNS"
  git -C "$GNS" remote add origin https://github.com/ValveSoftware/GameNetworkingSockets.git
fi
git -C "$GNS" fetch -q --depth 1 origin "$GNS_COMMIT"
git -C "$GNS" checkout -q --force "$GNS_COMMIT"
python3 "$HERE/source/apply-android-patch.py" "$GNS" > /dev/null

# 5. The wrapper library
log "Building libsts2_gns.so"
rm -rf "$WORK/gns-android"
cmake -S "$HERE/source" -B "$WORK/gns-android" -G Ninja "${ANDROID_CMAKE[@]}" -DGNS_SOURCE="$GNS" \
  -DProtobuf_INCLUDE_DIR="$WORK/android/include" -DProtobuf_LIBRARY="$WORK/android/lib/libprotobuf.a" \
  -DProtobuf_LITE_LIBRARY="$WORK/android/lib/libprotobuf-lite.a" -DProtobuf_PROTOC_EXECUTABLE="$WORK/host/bin/protoc" \
  -DOPENSSL_ROOT_DIR="$WORK/android" -DOPENSSL_INCLUDE_DIR="$WORK/android/include" \
  -DOPENSSL_CRYPTO_LIBRARY="$WORK/android/lib/libcrypto.a" -DOPENSSL_SSL_LIBRARY="$WORK/android/lib/libssl.a" \
  -DUSE_CRYPTO=OpenSSL -DUSE_CRYPTO25519=Reference > "$WORK/gns.log"
cmake --build "$WORK/gns-android" --target sts2_gns -j "$JOBS" >> "$WORK/gns.log"

mkdir -p "$OUT"
"$NDK_BIN/llvm-strip" --strip-unneeded -o "$OUT/libsts2_gns.so" "$WORK/gns-android/libsts2_gns.so"
# The APK gets the stripped library; the unstripped one has the same build ID, so Sentry can use
# it to name the functions in native crash reports.
if [[ -n "$SYMBOLS" ]]; then
  BUILD_ID="$("$NDK_BIN/llvm-readelf" -n "$WORK/gns-android/libsts2_gns.so" | awk '/Build ID/{print $3}')"
  mkdir -p "$SYMBOLS/$BUILD_ID/$ABI"
  cp "$WORK/gns-android/libsts2_gns.so" "$SYMBOLS/$BUILD_ID/$ABI/libsts2_gns.so"
  log "Symbols kept: $SYMBOLS/$BUILD_ID/$ABI"
fi

# Checks: 16 KB page alignment (Android 15+ devices) and the exported entry points.
if "$NDK_BIN/llvm-readelf" -lW "$OUT/libsts2_gns.so" | awk '$1=="LOAD" && $NF!="0x4000"{bad=1} END{exit bad}'; then
  log "16 KB page alignment: OK"
else
  echo "libsts2_gns.so is not 16 KB aligned" >&2; exit 4
fi
EXPORTS="$("$NDK_BIN/llvm-nm" -D --defined-only "$OUT/libsts2_gns.so" | grep -c ' T sts_gns_' || true)"
log "Exported sts_gns_ functions: $EXPORTS"
log "Built: $OUT/libsts2_gns.so  sha256 $(sha256sum "$OUT/libsts2_gns.so" | cut -d' ' -f1)"
echo "STEAM P2P BUILD DONE"
