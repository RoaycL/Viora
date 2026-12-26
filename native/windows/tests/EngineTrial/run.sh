#!/usr/bin/env bash
# Builds the engine, generates C# bindings and runs the Windows trial logic test.
# Needs: cargo, dotnet 10, uniffi-bindgen-cs v0.12.1+v0.32.2 on PATH.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
engine="$here/../../../engine"
cargo build --release --locked --manifest-path "$engine/Cargo.toml"
out="$engine/target/bindings/cs"
rm -rf "$out" && mkdir -p "$out"
(cd "$engine" && uniffi-bindgen-cs --library target/release/libviora_engine.so --out-dir "$out" >/dev/null)
LD_LIBRARY_PATH="$engine/target/release${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}" \
  dotnet run --project "$here/EngineTrialTest.csproj" -p:BindingsDir="$out"
