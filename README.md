# SideSpan

> **Turn a spare Intel MacBook into a low-latency extended display for Windows over a single Ethernet cable.**  
> **通过网线，使 Mac 成为 Windows 的低延迟拓展屏（开源 GPL-3.0）。**

- **Version**: `v1.0.0` (see [CHANGELOG.md](./CHANGELOG.md))
- **License**: GNU General Public License v3.0 (GPL-3.0) — see [LICENSE](./LICENSE) and [THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md)
- **Platforms**: Windows 11 `x64` (Host) ↔ macOS 13+ Intel `x86_64` (Receiver)

---

## Why SideSpan? / 为什么选择 SideSpan？

| Capability / 特性 | SideSpan `v1.0.0` | Manual Sunshine + Moonlight | Duet Display / Commercial Apps |
| --- | --- | --- | --- |
| **Text clarity & latency** | `HEVC 4:4:4 8-bit` + `DisplayImmediately` zero-buffer, `~1 ms` wired RTT | Good if manually tuned; easy to lose settings | Varies; compression/subscription tiers |
| **Zero manual IP setup** | `IPv6 Link-Local (fe80::)` + wired-only mDNS (`_sidespan._udp.local.`) | Manual IP / router setup | Depends on Bonjour / USB / account |
| **Windows Sunshine isolation** | Managed private instance (`port 48989`, DPAPI creds); **zero conflict** with existing Sunshine | Shares or conflicts with gaming config | Proprietary driver/server |
| **Display safety & window rescue** | Sole `DisplayConfig` owner (`MonitorDevicePath` + EDID), `≤ 5 s` auto-restore + off-screen window rescue | Manual disable/restore on crash or unplug | Sometimes leaves ghost displays |
| **No Web UI / No SSH for users** | In-app 4-digit PIN pairing + direct read-only HTTP DMG installer | Sunshine Web UI + Moonlight setup | Installer + account login |
| **License & cost** | **Free & Open Source (GPL-3.0)** | Free & Open Source | Paid / Subscription |

---

## Screenshots / 界面预览

| Windows Host — WinUI 3 (Dark) | Windows Host — WinUI 3 (Light) |
| --- | --- |
| ![Windows Host Dark](./assets/screenshots/windows-host-dark.png) | ![Windows Host Light](./assets/screenshots/windows-host-light.png) |

| Built-in Mac Installer (Bundled DMG) | macOS Receiver — Native SwiftUI (Dark) |
| --- | --- |
| ![Windows Install Mac Dialog](./assets/screenshots/windows-install-mac-dialog.png) | ![macOS Status and Pairing](./assets/screenshots/mac-menubar-status.png) |

| Windows Shortcuts & About | Rounded Native Pairing Dialog |
| --- | --- |
| ![Windows Shortcuts and About](./assets/screenshots/windows-host-about.png) | ![Windows Pairing Dialog](./assets/screenshots/windows-pairing-dialog.png) |

| macOS On-Demand PIN Pairing Sheet | macOS Diagnostics & About |
| --- | --- |
| ![macOS Pairing Sheet](./assets/screenshots/mac-native-pairing-sheet.png) | ![macOS Diagnostics](./assets/screenshots/mac-native-diagnostics.png) |

> *Both desktop apps share a flat classic system blue (`#0078D4`) dual-screen bridge icon. Windows uses **WinUI 3 (`MicaBackdrop` + `NavigationView`)**; macOS uses **pure native SwiftUI / AppKit** (`window.appearance = nil`) so it automatically adapts across macOS 13–26. A 15–30 s screen-recording GIF is tracked as an optional post-`v1.0.0` enhancement.*

---

## Quick Start (3 Steps) / 极简 3 步上手

Download the latest `v1.0.0` artifacts (`SideSpan-Setup-1.0.0-x64.exe` and `SideSpan-1.0.0-x86_64.dmg`, plus `SHA256SUMS.txt`) from this repository's **Releases** page.

### Step 1 — Install on Windows (`SideSpan-Setup-1.0.0-x64.exe`)
1. Connect Windows and Mac directly with a Gigabit Ethernet cable (USB-C/Thunderbolt Gigabit adapter works great on MacBook; **no manual IP or gateway needed** — `IPv6 Link-Local` + mDNS handles discovery automatically).
2. Run `SideSpan-Setup-1.0.0-x64.exe` (or extract the portable zip). Both packages use a minimalist 5-item root layout (`SideSpan.exe`, `runtime/`, `LICENSE`, `THIRD_PARTY_NOTICES.md`, `SUNSHINE_SOURCE_OFFER.txt`) — all .NET/WinUI dependencies, the unmodified private Sunshine runtime, and the matching macOS DMG are neatly tucked inside `runtime/`. The installer adds scoped firewall rules (`SideSpan-Host-TCP` / `SideSpan-Host-UDP`) and checks whether **Virtual Display Driver (`MttVDD`, MIT)** is installed (<https://github.com/VirtualDrivers/Virtual-Display-Driver>).
3. Launch **SideSpan** (`SideSpan.exe` — main window + system tray; you can also create or refresh Start Menu / Desktop shortcuts directly from **「主页 → 快捷方式」**, and cleanly uninstall from **「维护与诊断 → 卸载 SideSpan」**).

### Step 2 — Install on macOS (`SideSpan-1.0.0-x86_64.dmg`)
1. Open **「安装 Mac 端」** in Windows SideSpan — the matching `SideSpan-1.0.0-x86_64.dmg` is **already bundled and ready**. Click **「开启直连下载」** to serve it read-only over the direct cable (no file browsing needed).
2. Open the DMG and drag `SideSpan.app` into **Applications** (non-admin users may drag into `~/Applications`).
3. **First launch on macOS 13+** (ad-hoc signed open-source build): right-click `SideSpan.app` → **Open** → click **Open** once to bypass Gatekeeper. Allow **Local Network** access when prompted.

### Step 3 — Pair Once & Span!
1. In the Mac menu-bar status window, click **「连接」** on your discovered Windows PC (`[有线直连 enX]`).
2. Enter the displayed 4-digit PIN into Windows SideSpan and confirm.
3. Subsequent connections are completely **PIN-less**!

### Fullscreen Shortcuts (macOS) / 全屏快捷键
- `Ctrl + Opt + Shift + Q` — Disconnect and return to the status window
- `Ctrl + Opt + Shift + R` — Flush decoder pipeline and request a fresh IDR keyframe
- `Ctrl + Opt + Shift + S` — Toggle live performance HUD (FPS / codec / RTT / enqueue time)

---

## Architecture / 架构概览

```mermaid
flowchart LR
    subgraph WIN["Windows 11 Host (SideSpan.Host)"]
        DC["DisplayManager\n(Query/SetDisplayConfig\nMonitorDevicePath + EDID)"]
        HB_S["HeartbeatServer\n(Dual AF_INET + AF_INET6\nUDP 48995, 1 Hz)"]
        MDNS["MdnsAdvertiser\n(_sidespan._udp.local.)"]
        SUN["Private Sunshine\n(port 48989, dd_option=disabled\nDPAPI creds, nvenc)"]
    end

    subgraph MAC["macOS 13+ Receiver (SideSpan.app)"]
        DISC["DiscoveryService\n(NWBrowser, wired-only)"]
        COORD["SessionCoordinator\n(P0 gate: wait vddActive+streamReady)"]
        HB_C["HeartbeatSessionClient\n(1 Hz hb / bye / sleep / vdd_lost)"]
        VT["VideoDisplayEngine\n(moonlight-common-c + VideoToolbox\nDisplayImmediately, zero buffer)"]
    end

    MDNS -->|"fe80::%enX + mDNS"| DISC
    HB_C <-->|"1 Hz UDP"| HB_S
    HB_S -->|"vddActive=true & streamReady=true"| COORD
    COORD -->|"HTTPS mTLS /launch (pinned DER)"| SUN
    SUN -->|"HEVC 4:4:4 8-bit over Direct GbE"| VT
    DC -.->|"2560x1600@60Hz VDD\n+ Semantic Restore"| SUN
```

### Core Safety Invariants
1. **Sole Layout Owner**: Sunshine's own display switching is disabled (`dd_configuration_option = disabled`); only `DisplayManager` touches display topology with `SDC_VALIDATE` pre-check.
2. **P0 Anti-Race Gate**: macOS never calls `/launch` until Windows confirms `ack(vddActive: true, streamReady: true)`.
3. **Zero Ghost Displays / Window Rescue**: Semantic recovery markers (never raw `AdapterLuid`) heal crashed sessions on startup or uninstall (`--recover-only`), and off-screen windows are rescued via `DWMWA_EXTENDED_FRAME_BOUNDS`.
4. **No Accidental Primary Leak**: `UnexpectedExit` on private Sunshine immediately broadcasts `vdd_lost x3`, clears the Mac screen, and restores the primary display.
5. **No Manual-Restore Rebound**: Receiving `vdd_lost("manual_restore" | "host_stopping")` stops the Mac heartbeat and enters `.idle`.

---

## Verified Hardware Baseline & Performance / 实测基线与性能

- **Windows Host**: Lenovo Legion Y7000P 2024, Windows 11 x64, primary `2560×1600 @ 165.04Hz`, RTX 4060 Laptop GPU (`hevc_nvenc`), `MttVDD 26.12.3.103` (`2560×1600 @ 60Hz`)
- **macOS Receiver**: Intel MacBook, macOS 13, USB-C Gigabit Ethernet (`AX88179B`), `VideoToolbox` hardware decode
- **Measured `v1.0.0` Results**:
  - Video mode: `2560×1600 @ 60Hz`, `HEVC 4:4:4 8-bit`, wired link RTT `1 ms`, `0` dropped frames across 20/20 stress cycles
  - Warm reconnect: `~8 s` observed interactively in `SideSpan.app` (Win `4.38–7.06 s`); automated 20-cycle cold-restart stress harness averaged `17.1 s` median (`16.2–20.2 s`, 20/20 PASS)
  - Disconnect / crash / manual restore: **`61–101 ms`** semantic layout restore (20-cycle median `89 ms`), primary refresh rate locked at `165.04Hz`
  - Private Sunshine crash detection: **`137 ms`** `UnexpectedExit` → immediate `vdd_lost` clear (zero primary leak)
  - Wi-Fi coexistence (30 s, both `en0` and `en7` active): wired `en7` carries **`99.985%`** of traffic (`48.2 MB` vs `7.1 KB`)

---

## Building from Source / 从源码构建

### Windows Host (`.NET 10 SDK` + `Inno Setup 6`)
```powershell
dotnet test src/windows/SideSpan.sln -c Release
# Build self-contained portable zip + Inno Setup installer (optional -RepoUrl, -DeployLocal):
powershell -NoProfile -ExecutionPolicy Bypass -File tools/packaging/windows/build-windows-release.ps1
```

### macOS Receiver (Command Line Tools only — no Xcode.app required)
Pre-built static dependencies (`moonlight-common-c`, `enet`, `nanors`, `OpenSSL 3.5.10`) live under `~/sidespan-deps/macos-x86_64/` (see `tools/scripts/provision-mac-tools.ps1`).
```powershell
# Drive build, tests, AppIcon.icns generation, and DMG packaging from Windows over SSH:
powershell -NoProfile -ExecutionPolicy Bypass -File tools/scripts/build-mac-release.ps1
```
Output artifacts are placed under `dist/` alongside `SHA256SUMS.txt`.

---

## Roadmap / 路线图

- Apple Silicon (`arm64`) / Universal2 macOS builds
- Developer ID signing & notarization (community-funded or CI)
- Customizable virtual display resolution / refresh presets (`1080p`, `1440p`, `2560×1600`, `120Hz`)
- Localized installer UI & demo GIF walkthrough

## License & Third-Party Notices / 开源协议与致谢

SideSpan is licensed under the **GNU General Public License v3.0 (GPL-3.0)** — see [LICENSE](./LICENSE).  
For exact third-party versions, commits, and corresponding source URLs (including `moonlight-common-c`, `OpenSSL 3.5.10`, unmodified bundled `Sunshine`, `Microsoft.WindowsAppSDK.WinUI`, and `Virtual Display Driver`), see [THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md) and [tools/packaging/windows/SUNSHINE_SOURCE_OFFER.txt](./tools/packaging/windows/SUNSHINE_SOURCE_OFFER.txt).
