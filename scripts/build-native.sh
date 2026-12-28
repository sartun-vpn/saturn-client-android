#!/usr/bin/env bash
set -euo pipefail

usage() {
  cat <<'EOF'
Usage: scripts/build-native.sh [--debug|--release]

Builds crates/saturn-ffi from the SATURN v1.0.0 Rust source and installs:
  src/Saturn.Android.App/libs/saturn/arm64-v8a/libsaturn_android.so
  src/Saturn.Android.App/libs/saturn/x86_64/libsaturn_android.so

Environment:
  SATURN_SRC   Path to the saturn checkout (default: ../saturn next to this repo)
  CONFIG       release (default) or debug; --debug overrides it
  ANDROID_NDK_HOME / ANDROID_NDK_ROOT / ANDROID_HOME / ANDROID_SDK_ROOT
               Used to locate the Android NDK

Requirements:
  rustup + Rust targets aarch64-linux-android and x86_64-linux-android
  cargo-ndk (cargo install cargo-ndk --locked)
  Android NDK with aarch64 and x86_64 toolchains
EOF
}

CONFIG="${CONFIG:-release}"
while [[ $# -gt 0 ]]; do
  case "$1" in
    --debug) CONFIG="debug"; shift ;;
    --release) CONFIG="release"; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "error: unknown argument: $1" >&2; usage >&2; exit 2 ;;
  esac
done
if [[ "$CONFIG" != "debug" && "$CONFIG" != "release" ]]; then
  echo "error: CONFIG must be 'debug' or 'release' (got '$CONFIG')" >&2
  exit 2
fi

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SATURN_SRC="${SATURN_SRC:-$ROOT/../saturn}"
if [[ ! -d "$SATURN_SRC" ]]; then
  echo "error: SATURN_SRC does not exist: $SATURN_SRC" >&2
  echo "       clone saturn-vpn/saturn next to this repo or set SATURN_SRC explicitly." >&2
  exit 1
fi
SATURN_SRC="$(cd "$SATURN_SRC" && pwd)"
if [[ ! -f "$SATURN_SRC/Cargo.toml" || ! -f "$SATURN_SRC/crates/saturn-ffi/Cargo.toml" ]]; then
  echo "error: $SATURN_SRC is not a saturn checkout (missing Cargo.toml or crates/saturn-ffi/Cargo.toml)" >&2
  exit 1
fi
if [[ ! -f "$SATURN_SRC/Cargo.lock" ]]; then
  echo "error: $SATURN_SRC/Cargo.lock is missing; a complete saturn source checkout is required" >&2
  exit 1
fi

for tool in cargo rustc rustup; do
  if ! command -v "$tool" >/dev/null 2>&1; then
    echo "error: $tool is required (install Rust via https://rustup.rs)" >&2
    exit 1
  fi
done
if ! cargo ndk --version >/dev/null 2>&1; then
  echo "error: cargo-ndk is not installed; run: cargo install cargo-ndk --locked" >&2
  exit 1
fi

find_ndk() {
  local candidate sdk latest
  for candidate in "${ANDROID_NDK_HOME:-}" "${ANDROID_NDK_ROOT:-}" \
                   "${ANDROID_NDK_LATEST_HOME:-}" "${ANDROID_NDK:-}"; do
    if [[ -n "$candidate" && -d "$candidate/toolchains/llvm/prebuilt" ]]; then
      printf '%s\n' "$candidate"
      return 0
    fi
  done
  for sdk in "${ANDROID_HOME:-}" "${ANDROID_SDK_ROOT:-}" \
             "$HOME/Android/Sdk" "/usr/local/lib/android/sdk"; do
    if [[ -z "$sdk" || ! -d "$sdk/ndk" ]]; then
      continue
    fi
    latest="$(find "$sdk/ndk" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | sort -V | tail -n 1 || true)"
    if [[ -n "$latest" && -d "$latest/toolchains/llvm/prebuilt" ]]; then
      printf '%s\n' "$latest"
      return 0
    fi
  done
  return 1
}

NDK="$(find_ndk || true)"
if [[ -z "$NDK" ]]; then
  echo "error: Android NDK not found. Set ANDROID_NDK_HOME, ANDROID_NDK_ROOT, or ANDROID_HOME/ANDROID_SDK_ROOT." >&2
  exit 1
fi
NDK="$(cd "$NDK" && pwd)"
export ANDROID_NDK_HOME="$NDK"
echo "Using SATURN source: $SATURN_SRC"
echo "Using Android NDK:   $NDK"

RUST_TARGETS=(aarch64-linux-android x86_64-linux-android)
INSTALLED_TARGETS="$(rustup target list --installed)"
for target in "${RUST_TARGETS[@]}"; do
  if ! grep -qx "$target" <<< "$INSTALLED_TARGETS"; then
    echo "Installing Rust target $target..."
    rustup target add "$target"
    INSTALLED_TARGETS="$(rustup target list --installed)"
  fi
done

OUT_ROOT="$ROOT/src/Saturn.Android.App/libs/saturn"
TMP_OUT="$(mktemp -d)"
cleanup() {
  rm -rf "$TMP_OUT"
}
trap cleanup EXIT

cargo_args=(build --locked -p saturn-ffi)
if [[ "$CONFIG" == "release" ]]; then
  cargo_args+=(--release)
fi

echo "Building saturn-ffi ($CONFIG) for arm64-v8a and x86_64 (Android API 24)..."
(
  cd "$SATURN_SRC"
  cargo ndk --platform 24 -t arm64-v8a -t x86_64 -o "$TMP_OUT" "${cargo_args[@]}"
)

for abi in arm64-v8a x86_64; do
  src="$TMP_OUT/$abi/libsaturn_ffi.so"
  if [[ ! -s "$src" ]]; then
    src="$(find "$TMP_OUT" -type f -path "*/$abi/*" -name 'libsaturn_ffi.so' -print -quit || true)"
  fi
  if [[ -z "$src" || ! -s "$src" ]]; then
    echo "error: cargo-ndk did not produce a non-empty libsaturn_ffi.so for $abi" >&2
    find "$TMP_OUT" -maxdepth 3 -type f -print >&2 || true
    exit 1
  fi
  dest_dir="$OUT_ROOT/$abi"
  mkdir -p "$dest_dir"
  install -m 0755 "$src" "$dest_dir/libsaturn_android.so"
done

for abi in arm64-v8a x86_64; do
  out="$OUT_ROOT/$abi/libsaturn_android.so"
  if [[ ! -s "$out" ]]; then
    echo "error: missing or empty $out" >&2
    exit 1
  fi
  echo "OK: $out ($(wc -c < "$out") bytes)"
done
echo "SATURN native Android libraries are ready."
