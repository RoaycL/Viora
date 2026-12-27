#!/usr/bin/env bash
# Builds the Rust engine (native/engine) for the TV app and generates its Kotlin bindings.
# Pass the NDK's LLVM prebuilt directory, e.g. .../toolchains/llvm/prebuilt/linux-x86_64.
#
# Outputs, both under native/android-tv/app/build/viora-rust/:
#   engineJniLibs/<abi>/libviora_engine.so   packaged by Gradle
#   kotlin/uniffi/viora_engine/viora_engine.kt   compiled by Gradle
# plus the host library native/engine/target/release/libviora_engine.so for JVM tests.
set -euo pipefail
if [[ $# != 1 || ! -d "$1/bin" ]]; then
  echo "Usage: $0 <Android NDK LLVM prebuilt directory>" >&2
  exit 2
fi
toolchain="${VIORA_RUST_TOOLCHAIN:-1.100.1}"
root=$(cd "$(dirname "$0")/../.." && pwd)
llvm=$(cd "$1" && pwd)
engine="$root/native/engine"
export CARGO_TARGET_DIR="$engine/target"
out="$root/native/android-tv/app/build/viora-rust"
stage=$(mktemp -d "${TMPDIR:-/tmp}/viora-tv-engine.XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

build() {
  local target="$1" prefix="$2" abi="$3"
  local driver="$llvm/bin/${prefix}24-clang"
  if [[ ! -x "$driver" ]]; then
    echo "Missing NDK API 24 clang for $abi: $driver" >&2
    return 2
  fi
  local key
  key=$(printf '%s' "$target" | tr '[:lower:]-' '[:upper:]_')
  # The C compiler and archiver are needed by the bundled SQLite and ring.
  env "CARGO_TARGET_${key}_LINKER=$driver" \
    "CC_${target//-/_}=$driver" "AR_${target//-/_}=$llvm/bin/llvm-ar" \
    "CARGO_TARGET_${key}_RUSTFLAGS=-C link-arg=-Wl,-z,max-page-size=16384" \
    cargo "+$toolchain" build --locked --release --lib --manifest-path "$engine/Cargo.toml" --target "$target"
  local lib="$engine/target/$target/release/libviora_engine.so"
  "$llvm/bin/llvm-strip" --strip-unneeded -o "$stage/$abi.so" "$lib"
  local alignment
  for alignment in $("$llvm/bin/llvm-readelf" -lW "$stage/$abi.so" | awk '$1 == "LOAD" {print $NF}'); do
    if (( alignment < 16384 )); then
      echo "Viora engine for $abi is not 16 KiB page compatible." >&2
      return 1
    fi
  done
}

build aarch64-linux-android aarch64-linux-android arm64-v8a
build armv7-linux-androideabi armv7a-linux-androideabi armeabi-v7a
build x86_64-linux-android x86_64-linux-android x86_64

# uniffi-bindgen reads cargo metadata, so it runs from the crate directory.
# Bindings come from the metadata embedded in the library itself, so they always match it.
(cd "$engine" && cargo "+$toolchain" run --locked --release --features bindgen --bin uniffi-bindgen -- generate --library "$engine/target/aarch64-linux-android/release/libviora_engine.so" \
  --language kotlin --no-format --out-dir "$stage/kotlin")
test -s "$stage/kotlin/uniffi/viora_engine/viora_engine.kt"
# Host library for the JVM unit test (EngineBrowserTest); never packaged.
cargo "+$toolchain" build --locked --release --lib --manifest-path "$engine/Cargo.toml"

# A failed build must not update an earlier complete set.
for abi in arm64-v8a armeabi-v7a x86_64; do
  mkdir -p "$out/engineJniLibs/$abi"
  install -m 644 "$stage/$abi.so" "$out/engineJniLibs/$abi/libviora_engine.so"
done
rm -rf "$out/kotlin"
mkdir -p "$out"
cp -r "$stage/kotlin" "$out/kotlin"
