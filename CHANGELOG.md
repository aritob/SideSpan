# Changelog

All notable changes to SideSpan are documented in this file.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0] - 2026-12-29

First open-source release (GPL-3.0) — 通过网线，使 Mac 成为 Windows 的低延迟拓展屏.

### Added — Windows Host (`SideSpan.Host` / `SideSpan.Core`)
- Minimalist 5-item install/portable root layout (`SideSpan.exe` lightweight launcher, `runtime/`, `LICENSE`, `THIRD_PARTY_NOTICES.md`, `SUNSHINE_SOURCE_OFFER.txt`) with all .NET/WinUI dependencies moved to `runtime\host\` (redundant satellite locales pruned), unmodified private Sunshine in `runtime\sunshine\`, and matching macOS DMG pre-bundled in `runtime\mac\`.
- Native **WinUI 3** unpackaged desktop app (`Microsoft.WindowsAppSDK.WinUI 1.8.260803003`, `MicaBackdrop`, 40 px extended titlebar, monochrome card `FontIcon` glyphs, dark/light system theme sync, 3-tab `NavigationView` `主页`/`安装 Mac 端`/`维护与诊断`, native rounded `DefaultContentDialogStyle` dialogs, Start Menu/Desktop shortcut buttons and Home About `ⓘ` card, safe Uninstall entry supporting both `unins000.exe` and portable cleanup, pure Win32 `Shell_NotifyIconW` tray + native `TrayMenuWindow` `MenuFlyout`, single instance, optional sign-in autostart) with a unified flat `#0078D4` dual-screen bridge icon (`SideSpan.ico`).
- Sole display layout manager powered by Win32 `QueryDisplayConfig` / `SetDisplayConfig` (`SDC_VALIDATE` pre-check), identifying the virtual monitor strictly by `MonitorDevicePath` + EDID (never hardcoded `DISPLAY#` or raw `AdapterLuid`).
- Idempotent virtual display activation (`2560×1600@60Hz`), preserving the primary display refresh rate (`165.04Hz` baseline).
- Semantic crash recovery markers (`recovery-marker.json`) and `--recover-only` safe teardown CLI entry for uninstallation; automatic off-screen window rescue using `DWMWA_EXTENDED_FRAME_BOUNDS`.
- Isolated private Sunshine lifecycle controller (`port 48989`, `address_family=both`, `dd_configuration_option=disabled`, `upnp/controller/keyboard/mouse=disabled`) with DPAPI-encrypted admin credentials, zero interference with user-installed Sunshine configs.
- Sunshine `2026.1227+` compatibility: `AllowAutoRedirect=false` for `307 -> /welcome`, modern `GET /api/csrf-token` + `GET /api/pin` (`pairing_id`) + `POST /api/pin` pairing flow (with legacy fallback), dynamic `{GUID}` `output_name` resolution with shared log reads (`FileShare.ReadWrite | FileShare.Delete`), and persistent `MonitorDevicePath → {GUID}` caching.
- Fast reconnect optimizations: cached `{GUID}` lookup, `80 ms` API readiness polling, one-shot `dxgi-info.exe` NVIDIA detection (`encoder = nvenc` when dGPU online, automatic fallback otherwise), and immediate `PushAckToActivePeerAsync` readiness push.
- Dual-socket UDP 1 Hz heartbeat server (`AF_INET` + `AF_INET6`, never `DualMode ::`) with `NetworkChange.NetworkAddressChanged` hot-rebind, 500 ms VDD liveness patrol, and `UnexpectedExit` crash detection broadcasting `vdd_lost x3`.
- Wired-only mDNS service advertisement (`_sidespan._udp.local.`).
- In-app macOS installer view auto-loading the pre-bundled `runtime\mac\SideSpan-1.0.0-x86_64.dmg` (one-click direct read-only HTTP DMG serving with optional custom DMG override) plus a folded advanced SSH updater targeting `~/Applications`.
- Unit test suite (`SideSpan.Core.Tests`, 48/48 passing).

### Added — macOS Receiver (`SideSpan.app` / `SideSpanCore`)
- Pure native **SwiftUI 4 + AppKit** macOS 13+ (`x86_64`, CLT-only) menu-bar app (`LSUIElement`) using `NavigationSplitView`, `Form.formStyle(.grouped)`, on-demand `.sheet` PIN pairing, official SF Symbols, `NSVisualEffectView` (`.hudWindow`) stats overlay, flat monochrome template menu-bar icon, and zero hardcoded `NSAppearance` (`window.appearance = nil`) so it automatically adapts across macOS 13–26. Statically linked against `moonlight-common-c`, customized `enet`, `nanors`, and OpenSSL 3.5.10 (`otool -L` zero Homebrew dependencies).
- Hardware-accelerated VideoToolbox + `AVSampleBufferDisplayLayer` renderer forcing `kCMSampleAttachmentKey_DisplayImmediately`, borderless 16:10 fullscreen (`makeBackingLayer()`), and `HEVC 4:4:4 8-bit` preference with automatic fallback.
- Full 5-step GameStream pairing (no Sunshine Web UI required) with isolated temporary keychain PKCS#12 import (`ss_import_p12_ephemeral`) preventing `login.keychain-db` certificate collisions, Keychain persistence (`dev.sidespan.client`), and fail-closed DER certificate pinning.
- Decoupled SideSpan `hostUuid` vs Sunshine internal `uniqueid` and dynamic `"Desktop"` `appId` resolution via `/applist`.
- Strict P0 anti-race gate: holds `/launch` until Windows confirms `ack(vddActive: true, streamReady: true)`.
- Proper `.idle` transition on `vdd_lost("manual_restore" | "host_stopping")` (stops heartbeat and prevents auto-reconnect rebound); auto-restores status window when leaving fullscreen.
- Keyboard shortcuts in fullscreen: `Ctrl+Opt+Shift+Q` (disconnect), `Ctrl+Opt+Shift+R` (flush/IDR recover), `Ctrl+Opt+Shift+S` (toggle stats HUD).
- Strict ATS (`NSAllowsLocalNetworking=true` only; build script rejects `NSAllowsArbitraryLoads`).
- Multi-resolution flat `#0078D4` `AppIcon.icns` (16–1024 px) matching Windows `SideSpan.ico`, generated purely with CoreGraphics/AppKit.
- Unit test suite (`SideSpanCoreTests`, 49/49 passing).

### Packaging & Compliance
- Windows self-contained Inno Setup installer (`SideSpan-Setup-1.0.0-x64.exe`, 0 warnings / 0 errors) and portable archive (`SideSpan-Portable-1.0.0-win-x64.zip`) with strict runtime whitelist (zero private keys/configs/logs), scoped inbound firewall rules (`SideSpan-Host-TCP` / `SideSpan-Host-UDP`), VDD check/guidance, and clean `--recover-only` uninstall.
- macOS compressed DMG (`SideSpan-1.0.0-x86_64.dmg`) with `/Applications` symlink, `首次打开说明.txt` (including ad-hoc Gatekeeper instructions), `LICENSE` (GPL-3.0), and `THIRD_PARTY_NOTICES.md`.
- Parameterized `-RepoUrl` in `build-windows-release.ps1` / `SideSpan.iss` (no placeholder URLs).
- Verified HTTP 200 upstream corresponding source URLs in `SUNSHINE_SOURCE_OFFER.txt` and `THIRD_PARTY_NOTICES.md`.

### Known Limitations
- macOS receiver builds target Intel `x86_64` (macOS 13+) for `v1.0.0`; Apple Silicon / Universal2 and Developer ID notarization are planned for future releases.
- First-time launch on macOS requires one-time right-click → Open due to ad-hoc signing.
- First cold start after reboot/cache miss may take longer while discovering and caching the virtual monitor's Sunshine `{GUID}`; subsequent warm reconnects take ~8 s end-to-end.
- Three-display physical hot-plug testing was not available on the reference hardware (protected by multi-monitor semantic topology unit tests).
