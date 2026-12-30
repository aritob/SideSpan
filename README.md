# SideSpan

通过网线，使 Mac 成为 Windows 的低延迟拓展屏（开源版跨平台 Sidecar）。

[![Latest Release](https://img.shields.io/github/v/release/aritob/SideSpan)](https://github.com/aritob/SideSpan/releases/latest)
![Windows 11 x64](https://img.shields.io/badge/Windows-11%20x64-0078D4)
![macOS 13+ Intel](https://img.shields.io/badge/macOS-13%2B%20x86__64-0078D4)
[![GPL-3.0 License](https://img.shields.io/badge/License-GPL--3.0-blue.svg)](LICENSE)

**v1.1.1 下载**：[Windows 安装包](https://github.com/aritob/SideSpan/releases/download/v1.1.1/SideSpan-Setup-1.1.1-x64.exe) · [Windows 便携包](https://github.com/aritob/SideSpan/releases/download/v1.1.1/SideSpan-Portable-1.1.1-win-x64.zip) · [macOS DMG（Intel x86_64）](https://github.com/aritob/SideSpan/releases/download/v1.1.1/SideSpan-1.1.1-x86_64.dmg) · [SHA-256 校验清单](https://github.com/aritob/SideSpan/releases/download/v1.1.1/SHA256SUMS.txt) · [全部发布版本](https://github.com/aritob/SideSpan/releases)

> [!NOTE]
> **平台支持说明**：当前 macOS 接收端**仅提供 Intel（`x86_64`，macOS 13+）原生版本**，暂未提供 Apple Silicon（M1/M2/M3/M4）原生构建（M 芯片经 Rosetta 2 尚未真机验证）。原生 `arm64` / `Universal2` 通用构建已列入后续 `v1.3.0` 路线图。

---

## 为什么选择 SideSpan？

| 特性 | SideSpan `v1.1.1` | 手动折腾 Sunshine + Moonlight | Duet Display 等商业扩展屏 |
| --- | --- | --- | --- |
| **文字锐度与延迟** | 默认 `HEVC 4:4:4 8-bit` + `DisplayImmediately` 零缓冲渲染，有线 RTT 约 **`1 ms`** | 需手动调参，配置易乱 | 视订阅档位与压缩策略而定 |
| **免手动配 IP** | `IPv6 Link-Local (fe80::)` + 仅限直连有线网卡 mDNS 自动发现 | 需手动配静态 IP 或路由 | 依赖 Bonjour / USB 驱动或账号 |
| **隔离用户原有 Sunshine** | 独立私有实例（偏移端口 `48989` + DPAPI 加密凭据），**零干扰**你原有的游戏串流配置 | 共用或互相覆盖配置 | 闭源驱动与后台服务 |
| **防鬼屏与窗口自动回收** | Windows `DisplayConfig` 单一布局管理（`MonitorDevicePath` + EDID），异常断连 **`≤ 5 s`** 自动恢复并拉回屏外窗口 | 崩溃或拔线后常残留虚拟屏与滞留窗口 | 偶发残屏或刷新率错乱 |
| **零网页、免开 SSH** | 应用内 4 位 PIN 配对 + Windows 内置 Mac 安装包一键直连下载 | 需进 Sunshine 网页端和 Moonlight 配置 | 需安装器与登录账号 |
| **开源协议与费用** | **免费开源（GNU GPL-3.0）** | 免费开源 | 付费 / 订阅制 |

---

## 界面预览

以下预览图使用脱敏示例数据。双端共用纯扁平经典系统蓝（`#0078D4`）双屏连接图标；Windows 端采用原生 **WinUI 3（Mica 材质 + 左侧导航）**，macOS 端采用**随系统版本自动演进的纯原生 SwiftUI / AppKit**（不硬编码外观，自动适配 macOS 13–26）。

| Windows — 连接（深色） | Windows — 连接（浅色） |
| --- | --- |
| ![Windows 连接深色](./assets/screenshots/windows-host-dark.png) | ![Windows 连接浅色](./assets/screenshots/windows-host-light.png) |

| Windows — 通用 | Windows — 维护与诊断 |
| --- | --- |
| ![Windows 通用](./assets/screenshots/windows-general.png) | ![Windows 维护与诊断](./assets/screenshots/windows-maintenance.png) |

| Windows — 安装 Mac 端（内置 DMG） | Windows — 关于与检查更新 |
| --- | --- |
| ![Windows 安装 Mac 端](./assets/screenshots/windows-install-mac-dialog.png) | ![Windows 关于](./assets/screenshots/windows-host-about.png) |

| macOS — 连接 | macOS — 显示（分辨率 / FPS / 码率 / 窗口模式） |
| --- | --- |
| ![macOS 连接](./assets/screenshots/mac-menubar-status.png) | ![macOS 显示](./assets/screenshots/mac-display-settings.png) |

| macOS — 通用（防熄屏 / 程序坞驻留） | macOS — 维护与诊断 |
| --- | --- |
| ![macOS 通用](./assets/screenshots/mac-general.png) | ![macOS 维护与诊断](./assets/screenshots/mac-native-diagnostics.png) |

| macOS — 关于与检查更新 | macOS — 按需 4 位 PIN 配对 Sheet |
| --- | --- |
| ![macOS 关于](./assets/screenshots/mac-about.png) | ![macOS 配对 Sheet](./assets/screenshots/mac-native-pairing-sheet.png) |

> 注：15–30 秒核心操作演示 GIF 计划作为 `v1.0.0` 之后的文档增强项补充。

---

## 极简 3 步上手

从 [GitHub Releases](https://github.com/aritob/SideSpan/releases) 下载最新版 `SideSpan-Setup-1.1.1-x64.exe`（已内置匹配的 macOS DMG，通常只需下载这一个文件；便携使用可选 `SideSpan-Portable-1.1.1-win-x64.zip`）。

### 第 1 步：在 Windows 安装并启动
1. 用一根千兆网线直连 Windows 与 Mac（MacBook 可配 USB-C/雷电千兆有线网卡；**无需手动配置 IP 或网关**，自动走 `IPv6 Link-Local` + mDNS 发现）。
2. 运行 `SideSpan-Setup-1.1.1-x64.exe`（默认装至 `C:\Program Files\SideSpan`，根目录精简为 `SideSpan.exe` + `runtime\` + 许可证文件）。安装器会自动配置受限入站防火墙规则（`SideSpan-Host-TCP` / `SideSpan-Host-UDP`），并检测是否已安装开源虚拟显示器驱动 **Virtual Display Driver（`MttVDD`，MIT 协议）**；若未安装，请从官方页面获取：<https://github.com/VirtualDrivers/Virtual-Display-Driver>。
3. 启动 **SideSpan**（主窗口 + 系统托盘常驻，可在「通用」一键创建桌面/开始菜单快捷方式，在「关于」手动检查更新或安全卸载）。

### 第 2 步：在 macOS 安装接收端
1. 打开 Windows 端左侧 **「安装 Mac 端」**（已自动内置 `3.17 MB` 的 `SideSpan-1.1.1-x86_64.dmg`，免手动找包），点击 **「开启直连下载」**（也可从 GitHub Releases 单独下载 DMG）。
2. 在 Mac 的 Safari 中打开页面显示的短地址下载 DMG，打开后将 `SideSpan.app` 拖入 **Applications**（非管理员账户可拖入 `~/Applications`）。
3. **macOS 首次打开放行**（本开源首发版采用本地 ad-hoc 签名）：如双击提示“无法验证开发者”，在 Finder 中 **右键点击 `SideSpan.app` → 打开 → 打开** 放行一次，并允许「本地网络」权限。启动后程序坞（Dock）与顶部菜单栏均会常驻图标，关闭主窗后点 Dock 图标即可唤回。

### 第 3 步：首次 4 位 PIN 配对，之后永久免 PIN
1. 在 Mac 端 SideSpan 窗口点击已发现的 Windows 主机旁的 **「连接」**（带 `有线 enX` 标识），Mac 会弹出 4 位配对码。
2. 在 Windows 端点击 **「配对 Mac」**，输入该 4 位 PIN 确认即可。
3. 首次配对完成后，后续所有重连完全**免输 PIN**！

### 全屏 / 窗口快捷键（macOS）
- `⌃⌥⇧Q`（`Ctrl + Opt + Shift + Q`）：断开扩展副屏并返回状态窗口
- `⌃⌥⇧F`（`Ctrl + Opt + Shift + F`）：实时热切换**无边框全屏 ↔ 可缩放窗口模式**（无需断流重连）
- `⌃⌥⇧R`（`Ctrl + Opt + Shift + R`）：刷新解码管线并强制请求关键帧（IDR）
- `⌃⌥⇧S`（`Ctrl + Opt + Shift + S`）：开关实时性能统计浮层（FPS / 编码 / RTT / 入队耗时）

---

## 核心安全与架构设计

```mermaid
flowchart LR
    subgraph WIN["Windows 11 主机端 (SideSpan.Host · WinUI 3)"]
        DC["DisplayManager\n(Query/SetDisplayConfig\nMonitorDevicePath + EDID)"]
        HB_S["HeartbeatServer\n(独立 AF_INET + AF_INET6\nUDP 48995, 1 Hz)"]
        MDNS["MdnsAdvertiser\n(_sidespan._udp.local.)"]
        SUN["隔离私有 Sunshine\n(端口 48989, dd_option=disabled\nDPAPI 凭据, nvenc)"]
    end

    subgraph MAC["macOS 13+ 接收端 (SideSpan.app · 纯原生 SwiftUI)"]
        DISC["DiscoveryService\n(NWBrowser, 仅限有线网卡)"]
        COORD["SessionCoordinator\n(P0 防抢跑门禁)"]
        HB_C["HeartbeatSessionClient\n(1 Hz 心跳 / bye / sleep / vdd_lost)"]
        VT["VideoDisplayEngine\n(moonlight-common-c + VideoToolbox\nDisplayImmediately 零缓冲)"]
    end

    MDNS -->|"fe80::%enX + mDNS"| DISC
    HB_C <-->|"1 Hz UDP 心跳"| HB_S
    HB_S -->|"vddActive=true & streamReady=true"| COORD
    COORD -->|"HTTPS mTLS /launch (固定 DER 证书)"| SUN
    SUN -->|"HEVC 4:4:4 8-bit 千兆直连"| VT
    DC -.->|"2560x1600@60Hz 虚拟屏\n+ 语义化崩溃恢复"| SUN
```

### 5 条核心稳定性不变量
1. **单一布局管理者**：关闭私有 Sunshine 自带显示器切换（`dd_configuration_option = disabled`），仅由 `DisplayManager` 经 `SDC_VALIDATE` 预检并按稳定的 `MonitorDevicePath` + EDID 启停虚拟屏，不依赖易漂移的 `DISPLAY#` 或 `AdapterLuid`。
2. **P0 防抢跑门禁**：macOS 端在收到 Windows 心跳确认 `ack(vddActive: true, streamReady: true)` 前绝不发起 `/launch`，杜绝虚拟屏尚未就绪导致串流锁死主屏 `0x0` 的竞态。
3. **零鬼屏与屏外窗口回收**：采用语义化崩溃恢复标记（零原始 LUID）在重启或卸载（`--recover-only`）时自动清理残留虚拟屏，并用 `DWMWA_EXTENDED_FRAME_BOUNDS` 将滞留窗口拉回主屏可见工作区。
4. **防误传主屏**：监听私有 Sunshine `UnexpectedExit`，异常退出时毫秒级连发 `vdd_lost x3` 通知 Mac 即时清屏并自动恢复主屏。
5. **手动恢复零反弹**：Mac 端收到 `vdd_lost("manual_restore" | "host_stopping")` 后立即停心跳切入 `.idle`，不会在 Windows 端点击「恢复主屏」后被自动重连顶回。

---

## 已实机验证硬件基线与性能数据

- **Windows 主机**：联想拯救者 Y7000P 2024，Windows 11 x64，主屏 `2560×1600 @ 165.04Hz`，RTX 4060 Laptop GPU（`hevc_nvenc`），`MttVDD 26.12.3.103`（`2560×1600 @ 60Hz`）
- **macOS 接收端**：Intel MacBook Pro（macOS 13），USB-C 千兆有线网卡（`AX88179B`），`VideoToolbox` 硬件解码
- **`v1.0.0` 实测数据**：
  - **画质与链路**：`2560×1600 @ 60Hz`、`HEVC 4:4:4 8-bit`，直连 RTT **`1 ms`**，连续 20/20 轮压测 **`0` 丢帧**
  - **热重连速度**：`SideSpan.app` 交互式热重连约 **`8 s`**（Windows 侧就绪 `4.38–7.06 s`）；自动化 20 轮连续冷启压测 20/20 全部通过（中位 `17.1 s`）
  - **断开与崩溃自愈**：正常退出、拔线、强杀或一键恢复后，语义恢复主屏仅需 **`51–101 ms`**（20 轮中位 `89 ms`），主屏全程稳锁 **`165.04Hz`**
  - **私有引擎异常防泄漏**：强杀私有 `sunshine.exe` 检测耗时 **`137 ms`**，立即清屏回收，零主屏画面泄漏
  - **Wi-Fi 共存隔离**：双端同时开启 Wi-Fi 实测 30 秒，千兆有线网卡 `en7` 承担 **`99.985%`** 流量（`48.2 MB` vs `7.1 KB`）

---

## 从源码构建

### Windows 主机端（`.NET 10 SDK` + `Inno Setup 6`）
```powershell
dotnet test src/windows/SideSpan.sln -c Release
# 构建绿色便携包与 Inno Setup 安装包（可选传入 -RepoUrl 与 -DeployLocal）：
powershell -NoProfile -ExecutionPolicy Bypass -File tools/packaging/windows/build-windows-release.ps1
```

### macOS 接收端（仅需 Command Line Tools，无需安装完整 Xcode.app）
静态依赖（`moonlight-common-c`、`enet`、`nanors`、`OpenSSL 3.5.10`）离线预编译至 `~/sidespan-deps/macos-x86_64/`（参见 `tools/scripts/provision-mac-tools.ps1`）。
```powershell
# 从 Windows 侧经直连 SSH 驱动 macOS 端编译、单测、生成扁平图标与打包 DMG：
powershell -NoProfile -ExecutionPolicy Bypass -File tools/scripts/build-mac-release.ps1
```
最终产物统一输出至 `dist/` 并自动更新 `SHA256SUMS.txt`。

---

## 路线图

- **`v1.2.0`**：连接会话状态机加固（冷启动自动重连、手动 IP 与 mDNS 统一主机标识、退避重连与合盖唤醒恢复、左右位置即时生效、网卡热插拔全链路联动、APIPA/IPv6 异步直连下载与 Retina 物理像素匹配）
- **`v1.3.0`**：**Apple Silicon（M 芯片 `arm64`）与 `Universal2` 通用 macOS 构建**（单包原生覆盖 Intel 与 M 系列 Mac）、GitHub Actions 自动化编译测试与可复现构建校验
- **`v1.4.0`**：视频解码回调性能剖析与优化、全口径丢帧/FPS 与建连分段遥测、防火墙与长尾稳定性打磨
- **长期项**：macOS Developer ID 签名与公证、15–30 秒核心操作演示 GIF 与英文 README / 多语言安装向导

## 开源协议与第三方致谢

SideSpan 基于 **GNU General Public License v3.0（GPL-3.0）** 开源，完整条款见 [LICENSE](./LICENSE)。  
全部第三方组件精确版本、提交号、许可证与上游对应源码地址（含 `moonlight-common-c`、`OpenSSL 3.5.10`、随 Windows 发行包内附的未修改 `Sunshine`、`Microsoft.WindowsAppSDK.WinUI` 与 `Virtual Display Driver`）详见 [THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md) 与 [tools/packaging/windows/SUNSHINE_SOURCE_OFFER.txt](./tools/packaging/windows/SUNSHINE_SOURCE_OFFER.txt)。
