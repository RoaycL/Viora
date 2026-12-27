#!/usr/bin/env bash
# Pass the NDK's LLVM prebuilt directory, e.g. .../toolchains/llvm/prebuilt/linux-x86_64.
set -euo pipefail
if [[ $# != 1 || ! -d "$1/bin" ]]; then
  echo "Usage: $0 <Android NDK LLVM prebuilt directory>" >&2
  exit 2
fi
root=$(cd "$(dirname "$0")/../.." && pwd)
llvm=$(cd "$1" && pwd)
toolchain="${VIORA_RUST_TOOLCHAIN:-1.100.1}"
core="$root/native/core"
out="$root/native/android-tv/app/build/viora-rust/jniLibs"
debug_out="$root/native/android-tv/app/build/viora-rust/debugJniLibs"
stage=$(mktemp -d "${TMPDIR:-/tmp}/viora-tv-rust.XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

build() {
  local target="$1" prefix="$2" abi="$3"
  local driver="$llvm/bin/${prefix}24-clang"
  if [[ ! -x "$driver" ]]; then
    echo "Missing NDK API 24 linker for $abi: $driver" >&2
    return 2
  fi
  local key
  key=$(printf '%s' "$target" | tr '[:lower:]-' '[:upper:]_')
  local shim="$stage/$abi-favorite-jni.o"
  "$driver" -std=c11 -Wall -Wextra -Wconversion -Werror -fPIC -I"$core/include" \
    -c "$core/src/favorite_jni.c" -o "$shim"
  env "CARGO_TARGET_${key}_LINKER=$driver" \
    "CARGO_TARGET_${key}_RUSTFLAGS=-C link-arg=-Wl,-z,max-page-size=16384 -C link-arg=$shim" CARGO_TARGET_DIR="$core/target" \
    cargo "+$toolchain" build --locked --offline --release --features favorite-jni --manifest-path "$core/Cargo.toml" --target "$target"
  local lib="$core/target/$target/release/libviora_core.so"
  local aligns
  aligns=$("$llvm/bin/llvm-readelf" -lW "$lib" | awk '$1 == "LOAD" {print $NF}')
  if [[ -z "$aligns" ]]; then
    echo "No ELF load segments in $abi Rust core." >&2
    return 1
  fi
  local alignment
  for alignment in $aligns; do
    if [[ ! "$alignment" =~ ^0x[0-9a-fA-F]+$ ]] || (( alignment < 16384 )); then
      echo "Viora Rust core for $abi is not 16 KiB page compatible." >&2
      return 1
    fi
  done
  mkdir -p "$stage/$abi"
  install -m 644 "$lib" "$stage/$abi/libviora_core.so"
  # The negotiated fixture JNI is deliberately not linked into libviora_core.
  # Its separate shared object is packaged by Gradle's Debug source set only.
  "$driver" -std=c11 -Wall -Wextra -Wconversion -Werror -fPIC -shared \
    -Wl,-z,defs,-z,max-page-size=16384,-soname,libviora_verified_fixture.so -I"$core/include" \
    "$core/src/verified_fixture_jni.c" -L"$stage/$abi" -lviora_core \
    -o "$stage/$abi/libviora_verified_fixture.so"
}

build aarch64-linux-android aarch64-linux-android arm64-v8a
build armv7-linux-androideabi armv7a-linux-androideabi armeabi-v7a
build x86_64-linux-android x86_64-linux-android x86_64

# A failed build must not update an earlier complete set.
for abi in arm64-v8a armeabi-v7a x86_64; do
  mkdir -p "$out/$abi" "$debug_out/$abi"
  install -m 644 "$stage/$abi/libviora_core.so" "$out/$abi/libviora_core.so"
  install -m 644 "$stage/$abi/libviora_verified_fixture.so" "$debug_out/$abi/libviora_verified_fixture.so"
done
