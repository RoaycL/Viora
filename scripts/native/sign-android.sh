#!/usr/bin/env bash
# The build runner never receives a release key. Only the main-only signing job
# may produce distribution APKs. Other runs exercise upgrades with disposable keys.
set -euo pipefail
umask 077
cd "$(dirname "$0")/../.."
tools="${ANDROID_HOME:?}/build-tools/36.0.0"
input="${RUNNER_TEMP:?}/android-input"
takeover="$RUNNER_TEMP/takeover"
dist="$RUNNER_TEMP/distribution"
mkdir -p "$takeover"
scratch=$(mktemp -d "$RUNNER_TEMP/android-signing.XXXXXXXX")
trap 'rm -rf "$scratch"' EXIT
store="$scratch/signing.p12"
candidate="$takeover/viora-tv-takeover.apk"
guard=(python3 -B scripts/native/verify_tv_release.py --build-tools "$tools")
sign=("$tools/apksigner" sign --v1-signing-enabled false --v2-signing-enabled true --v4-signing-enabled false)
printf '%s  %s\n' 246cad551bfde7883de9677dcb62d59e24eccd547aa03c629cffd0f0e66339ba "$input/stable.apk" | shasum -a 256 -c -

case "${1:-}" in
  rehearsal)
    # The fixture is a copy of the pinned legacy app. Give both APKs a
    # single-use certificate so no contributor needs a distribution key.
    export REHEARSAL_PASSWORD
    REHEARSAL_PASSWORD=$(openssl rand -hex 32)
    keytool -genkeypair -keystore "$store" -storetype PKCS12 -storepass:env REHEARSAL_PASSWORD \
      -alias rehearsal -keyalg RSA -keysize 2048 -validity 3 -dname 'CN=Viora Rehearsal'
    pin=$(keytool -exportcert -keystore "$store" -storepass:env REHEARSAL_PASSWORD -alias rehearsal | shasum -a 256 | cut -d' ' -f1)
    sign+=(--v3-signing-enabled false --ks "$store" --ks-pass env:REHEARSAL_PASSWORD --ks-key-alias rehearsal)
    "${sign[@]}" --out "$takeover/stable.apk" "$input/stable.apk"
    "${sign[@]}" --out "$candidate" "$input/app-release-unsigned.apk"
    "${guard[@]}" "$candidate" --rehearsal "$pin"
    ;;
  production)
    : "${ANDROID_SIGNING_PASSWORD:?Missing release password}" "${ANDROID_SIGNING_P12:?Missing signing store}"
    [[ "${VERSION:?}" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-beta[0-9]+)?$ ]] || exit 1
    printf '%s' "$ANDROID_SIGNING_P12" | base64 --decode > "$store"
    unset ANDROID_SIGNING_P12
    mkdir -p "$dist"
    identity=(--ks "$store" --ks-pass env:ANDROID_SIGNING_PASSWORD)
    sign+=(--v3-signing-enabled true --rotation-min-sdk-version 33 --lineage native/android-tv/signing/viora.lineage
      "${identity[@]}" --ks-key-alias viora-legacy --next-signer "${identity[@]}" --ks-key-alias viora-android)
    package() {
      local abi=${1:-} apk="$dist/Viora-$VERSION-android${1:+.split-$1}.apk"
      "${sign[@]}" --out "$apk" "$input/app-${abi:+$abi-}release-unsigned.apk"
      if [[ -n "$abi" ]]; then set -- --abi "$abi"; fi
      "${guard[@]}" "$apk" --production "$@"
    }
    package
    for abi in arm64-v8a armeabi-v7a x86_64; do package "$abi"; done
    # Test the exact file that will be published against the untouched old APK.
    cp "$input/stable.apk" "$takeover/stable.apk"
    cp "$dist/Viora-$VERSION-android.apk" "$candidate"
    ;;
  *) echo 'Expected production or rehearsal' >&2; exit 2 ;;
esac
