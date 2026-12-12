#!/usr/bin/env bash
# Builds the native-mode tools for Android arm64 from pinned sources: the programs Spirelink runs on
# the phone to compile the game's assembly to native code.
#
# Usage: native/aot/build-android.sh [--work DIR] [--out DIR] [--jobs N]
#   --work DIR   scratch folder for downloads and builds (default: ./build/aot-tools)
#   --out DIR    where the libraries are copied (default: android/libs/release/arm64-v8a)
#   --jobs N     parallel compile jobs (default: all cores)
#   --help       show this text
#
# Runs on Linux (or WSL). Needs: bash, curl, unzip, tar, xz, cmake >= 3.20, ninja, python3 and a
# host C/C++ compiler. Every download is checked against the SHA-256 pinned below.
#
# Outputs (executables named like libraries, because Android only extracts lib*.so files to the
# app's native library folder, the one place an app may run programs from):
#   libspirelink-aot-driver.so  source/aot_driver.c: runs Mono's AOT compiler (mono_main)
#   libspirelink-llvm-mc.so     LLVM's assembler: Mono's AOT output (.s) -> object file
#   libspirelink-lld.so         LLVM's linker: object file -> shared library; it is a multi-call
#                               program, so under this name it must be run as "... -flavor gnu"
# LLVM is built for the AArch64 target only, with libc++ linked in statically and no zlib, zstd,
# libxml2 or terminfo, so the programs need nothing beyond Android's libc, libm and libdl.
set -euo pipefail

NDK_VERSION="r28b"                 # same NDK as the rest of the APK (28.1.13356709)
NDK_SHA256="e9f2759862cecfd48c20bbb7d8cfedbb020f4d91b5f78d9a2fc106f7db3c27ed"
LLVM_VERSION="19.1.7"
LLVM_SHA256="82401fea7b79d0078043f7598b835284d6650a75b93e64b6f761ea7b63097501"
ANDROID_API=29
ABI="arm64-v8a"

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$HERE/../.." && pwd)"
WORK="$REPO/build/aot-tools"
OUT="$REPO/android/libs/release/$ABI"
JOBS="$(nproc)"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --work) WORK="$2"; shift 2 ;;
    --out) OUT="$2"; shift 2 ;;
    --jobs) JOBS="$2"; shift 2 ;;
    --help|-h) sed -n '2,20p' "$0"; exit 0 ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

mkdir -p "$WORK/downloads" "$OUT"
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
NDK_BIN="$NDK/toolchains/llvm/prebuilt/linux-x86_64/bin"

# 2. The AOT driver (small C program; 16 KB page alignment like the rest of the APK)
log "Building libspirelink-aot-driver.so"
"$NDK_BIN/clang" --target="aarch64-linux-android$ANDROID_API" -O2 -fPIE -pie \
  -Wl,-z,max-page-size=16384 -o "$WORK/aot-driver" "$HERE/aot_driver.c" -ldl
"$NDK_BIN/llvm-strip" -o "$OUT/libspirelink-aot-driver.so" "$WORK/aot-driver"

# 3. LLVM source
fetch "https://github.com/llvm/llvm-project/releases/download/llvmorg-$LLVM_VERSION/llvm-project-$LLVM_VERSION.src.tar.xz" \
  "llvm-project-$LLVM_VERSION.src.tar.xz" "$LLVM_SHA256"
SRC="$WORK/llvm-project-$LLVM_VERSION.src"
if [[ ! -d "$SRC" ]]; then
  log "Unpacking LLVM"
  tar -xJf "$WORK/downloads/llvm-project-$LLVM_VERSION.src.tar.xz" -C "$WORK"
fi

LLVM_COMMON=(
  -G Ninja -DCMAKE_BUILD_TYPE=Release -DLLVM_TARGETS_TO_BUILD=AArch64 -DLLVM_ENABLE_PROJECTS=lld
  -DLLVM_INCLUDE_TESTS=OFF -DLLVM_INCLUDE_EXAMPLES=OFF -DLLVM_INCLUDE_BENCHMARKS=OFF
  -DLLVM_ENABLE_ZLIB=OFF -DLLVM_ENABLE_ZSTD=OFF -DLLVM_ENABLE_LIBXML2=OFF -DLLVM_ENABLE_TERMINFO=OFF
)

# 4. Host tablegen tools (they generate code during the cross build)
if [[ ! -x "$WORK/llvm-host/bin/llvm-tblgen" ]]; then
  log "Building LLVM host tablegen"
  cmake -S "$SRC/llvm" -B "$WORK/llvm-host" "${LLVM_COMMON[@]}" > "$WORK/llvm-host.log"
  ninja -C "$WORK/llvm-host" -j "$JOBS" llvm-tblgen llvm-min-tblgen >> "$WORK/llvm-host.log"
fi

# 5. llvm-mc and lld for Android
log "Building llvm-mc and lld for Android"
cmake -S "$SRC/llvm" -B "$WORK/llvm-android" "${LLVM_COMMON[@]}" \
  -DCMAKE_TOOLCHAIN_FILE="$NDK/build/cmake/android.toolchain.cmake" \
  -DANDROID_ABI="$ABI" -DANDROID_PLATFORM="android-$ANDROID_API" -DANDROID_STL=c++_static \
  -DANDROID_SUPPORT_FLEXIBLE_PAGE_SIZES=ON \
  -DLLVM_HOST_TRIPLE=aarch64-linux-android -DLLVM_NATIVE_TOOL_DIR="$WORK/llvm-host/bin" \
  -DLLVM_TABLEGEN="$WORK/llvm-host/bin/llvm-tblgen" \
  -DLLVM_BUILD_LLVM_DYLIB=OFF -DLLVM_LINK_LLVM_DYLIB=OFF -DLLVM_ENABLE_PIC=ON \
  -DLLVM_INCLUDE_UTILS=OFF -DLLVM_INCLUDE_DOCS=OFF \
  -DLLVM_ENABLE_LIBEDIT=OFF -DLLVM_ENABLE_LIBPFM=OFF > "$WORK/llvm-android.log"
ninja -C "$WORK/llvm-android" -j "$JOBS" llvm-mc lld >> "$WORK/llvm-android.log"
"$NDK_BIN/llvm-strip" -o "$OUT/libspirelink-llvm-mc.so" "$WORK/llvm-android/bin/llvm-mc"
"$NDK_BIN/llvm-strip" -o "$OUT/libspirelink-lld.so" "$WORK/llvm-android/bin/lld"

# 6. Report: each must be an aarch64 PIE program that only needs Android's system libraries.
for lib in libspirelink-aot-driver.so libspirelink-llvm-mc.so libspirelink-lld.so; do
  log "$lib: $(stat -c %s "$OUT/$lib") bytes, needs: $("$NDK_BIN/llvm-readelf" -d "$OUT/$lib" | grep NEEDED | sed 's/.*\[\(.*\)\]/\1/' | tr '\n' ' ')"
done
log "Done -> $OUT"
