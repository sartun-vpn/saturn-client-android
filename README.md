<p align="center">
  <img src="https://raw.githubusercontent.com/saturn-vpn/.github/main/assets/banners/saturn-client-android.svg" alt="Saturn for Android" width="100%" />
</p>

<p align="center">
  <a href="https://github.com/saturn-vpn/saturn-client-android/actions/workflows/ci.yml"><img src="https://github.com/saturn-vpn/saturn-client-android/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
  <a href="https://github.com/saturn-vpn/saturn-client-android/actions/workflows/emulator-e2e.yml"><img src="https://github.com/saturn-vpn/saturn-client-android/actions/workflows/emulator-e2e.yml/badge.svg" alt="Emulator E2E" /></a>
  <a href="https://github.com/saturn-vpn/saturn-client-android/releases/latest"><img src="https://img.shields.io/github/v/release/saturn-vpn/saturn-client-android?color=5B8DEF&label=release" alt="Latest Release" /></a>
  <a href="https://saturn-vpn.github.io/clients/android"><img src="https://img.shields.io/badge/docs-saturn--vpn.github.io-8B5CF6" alt="Docs" /></a>
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4" alt=".NET 10" />
  <img src="https://img.shields.io/badge/Android-API%2024%2B-3DDC84" alt="Android API 24+" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-10D99B" alt="MIT License" /></a>
</p>

<p align="center">
  <a href="https://saturn-vpn.github.io/">Website</a> ·
  <a href="https://saturn-vpn.github.io/clients/android">Docs</a> ·
  <a href="https://github.com/saturn-vpn/saturn-panel">Panel</a> ·
  <a href="https://github.com/saturn-vpn/saturn">Protocol</a> ·
  <a href="https://github.com/saturn-vpn/saturn-client-windows">Windows</a> ·
  <a href="https://github.com/saturn-vpn/saturn-client-macos">macOS</a> ·
  <a href="https://github.com/saturn-vpn/saturn-client-ios">iOS</a> ·
  <a href="https://github.com/saturn-vpn/saturn-client-shared">Shared Core</a>
</p>

# Saturn for Android

An open-source native Android VPN client, version **2.0.1**, built with **.NET 10 for Android**, `VpnService`, and the shared portable [saturn-client-shared](https://github.com/saturn-vpn/saturn-client-shared) core (`shared/` submodule). Powered by the native **SATURN v1.0.1** Rust core via JNI: `SaturnClient.java` loads `libsaturn_android.so`, built from the upstream `saturn/crates/saturn-ffi` (with its Android JNI module) on top of `saturn-core`/`saturn-node` (MIT). Native libraries are built at build time by `scripts/build-native.sh` into `src/Saturn.Android.App/libs/saturn/<abi>/` and are not committed to this repository (`libs/saturn/` is git-ignored).

## What's included

- **`src/Saturn.Platform.Android`** (`net10.0`) — portable, unit-tested Android adapters:
  - `AndroidAppPaths` — app container storage (`FilesDir`);
  - `AndroidSecretProtector` — AES-256-GCM envelope encryption backed by `IAndroidKeystoreBridge` (legacy `plain1:` read support);
  - `AndroidVpnBackend` (`SupportsProxyMode = false`) — `VpnService` session state machine, split-tunneling route compiler, and engine TOML payload;
  - `AndroidEmbeddedEngineManager` — status-only manager reporting the embedded `libsaturn_android.so` as SATURN engine v1.0.1 (no runtime download).
- **`src/Saturn.Android.App`** (`net10.0-android`) — native Android app head featuring:
  - `MainActivity` — 5-tab UI (`Home`, `Servers`, `Routing`, `Logs`, `Settings`), persistent floating dock, 60fps `KineticOrbView` with proper animator lifecycle cleanup, density-independent layout, TalkBack accessibility labels, fail-closed `AndroidKeystoreBridge` persistent master key, one-link invite import (`https://…/s/…` and `saturn://v1?sub=…` via the shared `InviteFlow`, no duplicate profiles), confirmation dialogs for server switching, deletion, and rule import, `POST_NOTIFICATIONS` runtime request (API 33+), `Dark`/`Light`/`System` (`UiMode`) theme support, `AutoReconnect`/`StealthMode`/`DefaultTransport`/`TunAllowIpv6`/`TunMtu` settings, and live stats via `SaturnClient.getStats()`;
  - `SaturnVpnService` — foreground `VpnService` (Android 12–14+ `FOREGROUND_SERVICE_TYPE_SPECIAL_USE` compliant) with Always-On restart handling (Android Keystore-encrypted persisted config or explicit unconfigured stop), DNS `:port` normalization with neutral fallback DNS, IPv6 toggle, disallowed-bypass tunneling (with Android OS "Block connections without VPN" settings shortcut for system-wide kill switch), `ic_vpn_notification` icon, signature-protected state broadcasts, synchronized native handle lifecycle, and socket protection;
  - `Java/org/saturn/core/SaturnClient.java` — dependency-free JNI binding for `libsaturn_android.so`;
  - Adaptive launcher icons (`mipmap-*`, `mipmap-anydpi-v26`) and R8/ProGuard keep rules (`proguard-rules.pro`).
- **`tests/Saturn.Android.Tests`** — unit tests for Android adapters and VPN session lifecycle.

## Installation

Download signed artifacts from [Releases](https://github.com/saturn-vpn/saturn-client-android/releases/latest) and verify checksums with `SHA256SUMS.txt`:

- `saturn-client-android-arm64.apk` — ARM64 phones and tablets;
- `saturn-client-android-x64.apk` — x86_64 emulators;
- `saturn-client-android-arm64.aab` — Google Play App Bundle (signed with the same release key).

## Build and test

Portable adapters & tests:

```bash
git clone --recursive https://github.com/saturn-vpn/saturn-client-android.git
cd saturn-client-android

python3 shared/scripts/check-ui-contract.py --repo .
dotnet build Saturn.Android.slnx -c Release
dotnet test Saturn.Android.slnx -c Release --no-build
```

### Build the native SATURN engine (required for APK/AAB)

`Saturn.Android.App.csproj` packages `libsaturn_android.so` from `src/Saturn.Android.App/libs/saturn/<abi>/`. Build it from `saturn/crates/saturn-ffi` (SATURN v1.0.1) before building the app:

```bash
# sibling saturn checkout next to this repo, or set SATURN_SRC=/path/to/saturn
git clone https://github.com/saturn-vpn/saturn.git ../saturn

cargo install cargo-ndk --locked
rustup target add aarch64-linux-android x86_64-linux-android
bash scripts/build-native.sh              # release: arm64-v8a + x86_64
# faster debug build for the emulator:
# bash scripts/build-native.sh --debug
```

The script finds the Android NDK via `ANDROID_NDK_HOME`/`ANDROID_NDK_ROOT`, or the latest `$ANDROID_HOME/ndk/*` / `$ANDROID_SDK_ROOT/ndk/*`, exports `ANDROID_NDK_HOME`, runs `cargo ndk --platform 24 -t arm64-v8a -t x86_64 -o <tmp> build --locked [-p saturn-ffi --release]`, renames `libsaturn_ffi.so` to `libsaturn_android.so`, and verifies both outputs are non-empty. CI checks out `saturn-vpn/saturn` at `v1.0.1` into `.saturn-src`, runs this script, then checks that `libsaturn_android.so` is inside both APKs and the AAB.

### Build the native Android app (`net10.0-android`)

After the `.so` files are in place:

```bash
dotnet workload install android
dotnet build src/Saturn.Android.App/Saturn.Android.App.csproj -c Release
```

## Release signing

Release APKs/AAB are signed in CI using repository secrets (`ANDROID_SIGNING_KEYSTORE_BASE64`, `ANDROID_SIGNING_STORE_PASSWORD`, `ANDROID_SIGNING_KEY_ALIAS`, `ANDROID_SIGNING_KEY_PASSWORD`) and verified with `apksigner verify`.

Full documentation is available at [https://saturn-vpn.github.io/clients/android](https://saturn-vpn.github.io/clients/android).

## Attribution & License

Application code is licensed under the **MIT License** ([LICENSE](LICENSE)). The upstream Saturn engine sources (`saturn/crates`, Saturn Contributors) and the native `libsaturn_android.so` built from them are licensed under **MIT**; see [third_party/saturn/LICENSE](third_party/saturn/LICENSE).
