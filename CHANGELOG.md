# 更新日志（Changelog）

本文件记录 **SideSpan** 的主要版本演进（遵循 [Semantic Versioning](https://semver.org/lang/zh-CN/)；纯文档更新不递增版本号也不单独重出安装包）。

## v1.2.3（2027-01-01）

- Windows 断开时即使显示恢复抛出异常，也会保留原记录并继续巡检，恢复成功后再允许连接。
- 预先启用的虚拟屏改模失败时还原原有布局，重复点击「恢复主屏」也会保留用户启用的屏幕。
- Windows 无法识别活动屏幕时保留恢复记录，待确认后再清理。启屏前查询失败时，点击「恢复主屏」会先复查屏幕归属。查询或快照保存失败后，重复恢复仍会保留用户预先启用的屏幕。
- 区分显示恢复记录损坏与暂时无法读取，阻止覆盖未解决的记录，并提示安全重试。
- Mac 在休眠前或唤醒重连期间主动断开后，即使有线主机稍后才出现，也会保持待机。清醒时再次拔插仍可自动连接。
- Mac 连续休眠后仅在最终唤醒时恢复一次会话，关闭自动连接时静默回到待机。
- 已知限制：macOS 发行包仅支持 Intel（x86_64）。

## v1.2.2（2027-01-01）

- Windows 多屏连接统一选定串流目标，首页按目标屏显示状态和模式。断开时还原预启用屏的方向及显示路径缩放。
- 拒绝无效会话标识和已结束会话的迟到心跳。历史显示恢复失败时保留原记录，恢复成功后再允许连接。
- Mac 空闲休眠后保留主动断开的选择，唤醒时静默待机。清醒时短暂断链不再解除连接抑制。
- 已知限制：macOS 发行包仅支持 Intel（x86_64）。

## v1.2.1（2026-12-31）

- 隐藏私有串流引擎托盘与通知，关闭其后台更新检查。
- 串流前核对本次启动的输出配置、设备映射和预期标识，拦截迟到的旧会话心跳。
- Windows 取消关机后可继续连接，恢复时保护其他显示器和预启用虚拟屏的原有模式与位置，状态卡同步显示实际拓扑。
- Mac 重连全程限制在 60 秒内。纯 IPv6 直连下载显示本地主机名，取消安装版卸载保留服务和自启。
- 已知限制：macOS 发行包仅支持 Intel（x86_64）。

## v1.2.0（2026-12-31）

- **连接与恢复**：Mac 冷启动读取既有配对，手动 IP 与自动发现共用主机身份。主动断开后抑制自动重连，异常中断按退避策略重试，等待虚拟屏就绪设有超时。
- **显示与设置**：按显示模式读取像素尺寸。Windows 按会话协商分辨率与刷新率，左右位置在下次连接生效，按字段合并设置并校准开机自启状态。
- **有线直连**：网卡变化后刷新发现、心跳和下载地址，支持 APIPA 子网与带作用域的 IPv6 直连，异步校验及传送 DMG。
- **安装与维护**：SSH 安装支持取消与总超时，确认卸载后才停止本目录进程。改进预发布版本排序和日志写盘失败时的诊断导出。

### 已知说明
- 当前 macOS 接收端**仅提供 Intel（`x86_64`，macOS 13+）原生版本**，暂不支持 Apple Silicon（M 芯片）原生运行（Rosetta 2 未实机验证）；原生 `Universal2` 通用构建规划于 `v1.3.0` 推出。

## v1.1.1（2026-12-30）

紧急稳定性、安全性与隐私热修复版本（Batch 1），集中闭合卸载误伤、主屏防误传硬门禁、显示恢复持久化、孤儿进程清理、证书固定 fail-closed、日志脱敏漏洞与发行隐私清理。

### 核心修复与加固
- **显示恢复、防重启复活与多屏保护（`FB-007` / `P1-07` / `P2-11`）**：
  - `DisplayTopology` 新增单次原子 `DisplaySnapshot`，彻底消除双次采样按索引对齐隐患；
  - 启用虚拟屏绝不写入 CCD 持久库；会话恢复前先在内存捕获前序拓扑与 `OwnedVddActivation`，仅关闭本会话启用的目标虚拟屏并**完整保留会话期间新接入的物理外接屏**，移除目标后在保留有效物理主屏前提下带 `SDC_SAVE_TO_DATABASE` 持久化（失败自动降级重试）；
  - 新增 Windows 关机/注销同步恢复钩子（原生 Win32 `WM_QUERYENDSESSION`/`WM_ENDSESSION` + `AppDomain.ProcessExit`，有界超时 ≤ 2.5 s）；
  - 手动「恢复主屏」支持清理无 marker 的残留活跃 `MttVDD`，并返回结构化结果（`Restored` / `OrphanVddDeactivated` / `NothingToRestore` / `SkippedNotOwned` / `Failed`），不再在无活跃虚拟屏时假报成功；恢复失败保留 marker 以备重试；
  - 关闭前先清除 `_vddActive` 消除 `VddPatrolLoopAsync` 误报竞态；修复实测捕获的 `manual_restore` 后同会话在途心跳 1 ms 内误重新拉起虚拟屏的竞态（抑制已手动恢复的旧 `sessionId`，Mac 主动重连生成新 `sessionId` 零延迟放行）。
- **主屏防误传硬门禁（`P0-01`）**：
  - 移除虚拟屏启用后的 `?? target` 伪成功兜底与 GDI 名称（`\\.\DISPLAYx`）放行路径；
  - `StreamHostController` 启动私有 Sunshine 前将旧日志轮转为 `sunshine-private.prev.log`，保证每次严格从字节 `0` 读取本次启动日志（根治 Sunshine 启动截断日志导致字节偏移跳过设备列表行的问题）；仅当本次启动日志实证 `config: 'output_name'` 与实时虚拟屏 `{GUID}` 一致时才允许下发 `streamReady=true`，否则立即停私有 Sunshine、回滚虚拟屏并进入可恢复错误态。
- **孤儿私有 Sunshine 根治（`P1-08`）**：
  - 新增 `ProcessJobObject`（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`），宿主异常终止或被强杀时内核即时回收私有 `sunshine.exe`（实测 300 ms 内同步退出）；
  - `--recover-only` 与残留清理仅在核对**完整可执行路径 + 启动时间**严格匹配 SideSpan 私有实例时才终止进程，绝不误杀用户默认 Sunshine。
- **卸载器零误伤加固（`P0-02`）**：
  - `SideSpan.iss` 移除 `[UninstallDelete]` 中的 `Type: filesandordirs; Name: "{app}\runtime"`，改为仅清理 Inno Setup 自身受管文件与 `dirifempty` 空目录链，100% 保护用户在 `{app}` 及 `{app}\runtime` 下存放的任意个人文件；
  - 移除 `taskkill /IM SideSpan.exe /F` 与 `SideSpan.Host.exe /F`，改用规范化完整 `ExecutablePath` 精确匹配，确保其他目录下的并发便携实例存活不受影响。
- **macOS 证书固定 Fail-Closed 与双端日志脱敏统一（`B2` / `B1`）**：
  - `PairingStore.swift` 将可空 `Data?` 替换为显式 `ServerTrustPolicy`（`.initialPairingTOFU` / `.pinnedDER(Data)`），已配对状态下若保存的服务端证书 PEM 损坏或为空，立即抛出 `PairError.corruptPinnedCertificate`，绝不静默降级为 TOFU；
  - 修复 macOS `DiagnosticLogger.swift` 原始字符串 `""` 双引号缺陷，统一双端脱敏规则（覆盖多行 PEM、`Authorization: Basic/Bearer`、JSON 凭据字段含转义引号、以及无引号/双引号/单引号 `key=value` 与查询参数）。
- **单一版本源、发行隐私清理与干净校验和（`C1` / `C2` / `C4`）**：
  - `VERSION`（`1.1.1`）作为全仓唯一版本源：`Launcher.cs` 与 `launcher.manifest` 构建期动态注入版本号、`SideSpan.iss` 未传 `/DAppVersion` 硬报错（`#error`）、`SideSpanCoreTests` 动态读取根 `VERSION`；
  - Windows 发布开启 `<PathMap>`、Release `<ContinuousIntegrationBuild>true</ContinuousIntegrationBuild>` 与 `-p:DebugType=none -p:DebugSymbols=false`，新增自动门禁扫描确认 **`PDB_COUNT=0`** 且自研二进制（`SideSpan.exe` / `SideSpan.Host.dll` / `SideSpan.Core.dll`）零编译机用户名与本机路径命中；macOS Release 启用 `-file-prefix-map` / `-ffile-prefix-map` 与 `strip -x`；
  - `dist/SHA256SUMS.txt` 每次严格仅基于当前 `v1.1.1` 的 3 个发行包重建。
- **自动化测试**：Windows `SideSpan.Core.Tests` **`66/66`** 全部通过（0 警告 0 错误）；macOS `SideSpanCoreTests` **`68/68`** 全部通过（`-warnings-as-errors`）。

### 已知说明
- 当前 macOS 接收端**仅提供 Intel（`x86_64`，macOS 13+）原生版本**，暂不支持 Apple Silicon（M 芯片）原生运行（Rosetta 2 未实机验证）；原生 `Universal2` 通用构建规划于 `v1.3.0` 推出。
- macOS 静态链接的预编译 `OpenSSL 3.5`（`libcrypto.a`）仍保留构建期 `OPENSSLDIR` 路径字符串；自研 Swift/C 代码已通过前缀映射与 `strip -x` 实现零路径泄露。

## v1.1.0（2026-12-30）

集中闭环 `v1.0.0` 首发后收集的 6 项真机体验反馈，并升级为双端 **5 栏高度对称** 导航结构。

### 新增与优化
- **macOS 串流防自动熄屏**：新增 `SleepPreventionGuard`（系统原生 `IOKit` `PreventUserIdleDisplaySleep` + `ProcessInfo.beginActivity`），仅在副屏运行期间生效、断开/待机/合盖即幂等释放（实机 `pmset -g assertions` 取证 `1 → 0`）；在「通用」页提供开关（默认开启）。
- **macOS 程序坞（Dock）常驻与标准主菜单**：移除 `Info.plist` 中的 `LSUIElement=true`，程序坞与 `⌘+Tab` 正常显示扁平 `#0078D4` 图标；保留顶部菜单栏图标、点击红叉驻留后台、点击 Dock 图标唤回主窗，并补齐标准应用/`编辑`（`⌘C/⌘V/⌘A`）/`窗口`（`⌘W/⌘M`）菜单；全屏副屏时依然自动隐藏程序坞与菜单栏。
- **自定义分辨率 / 帧率 / 比特率 / 窗口模式（向后兼容协商）**：
  - 心跳包新增可选字段 `width`/`height`/`fps`，`ack` 可选回传实际生效 `activeWidth`/`activeHeight`/`activeFps`（100% 兼容 `v1.0.0`）；
  - Windows `DisplayManager` 支持模式变更与 **3 级 `SDC_VALIDATE` 安全回退**（目标 → 同分辨率 `60 Hz` → 安全默认 `2560×1600 @ 60 Hz`），实机验证不支持档位自动安全落回零黑屏；
  - macOS「显示」页开放分辨率（含自动匹配本机屏幕与 `2560×1600` / `1920×1200` / `2880×1800` / `2560×1440` / `1920×1080`）、帧率（`60 / 90 / 120 FPS`）、比特率（`20–150 Mbps`）、编码格式与**无边框全屏 / 可缩放窗口模式**切换，新增 **`⌃⌥⇧F`** 实时热切换（窗口模式下点红叉安全断开并恢复主屏）。
- **双端 5 栏对称导航与首页状态卡精简**：
  - Windows：`连接` / `通用` / `维护与诊断` / `安装 Mac 端` / `关于`（卸载卡片移至「关于」页，使「维护与诊断」与 macOS 1:1 对称）；
  - macOS：`连接` / `显示` / `通用` / `维护与诊断` / `关于`（严格保持 `window.appearance = nil`，零硬编码色/边框）；
  - 首页顶部状态卡严格收束至 **3 行单行不换行**，完整 IPv4/IPv6 Link-Local/mDNS/VDD 详情统一收纳至「维护与诊断」并支持一键复制。
- **双端手动「检查更新」**：双端「关于」页新增只读手动「检查更新」按钮（查询 GitHub Releases API、严格 SemVer 比对与 `https://github.com/aritob/SideSpan/releases/` URL 白名单校验、离线友好中文提示，绝不后台静默轮询）。
- **自动化测试**：Windows `SideSpan.Core.Tests` **`63/63`** 全部通过；macOS `SideSpanCoreTests` 全绿（含心跳可选模式编解码、回退协商与 `UpdateChecker` 单元测试）。

### 已知限制 / 待优化备注
- macOS「自动匹配本机屏幕」当前按 `NSScreen.frame × backingScaleFactor` 计算，当系统开启缩放（如 2560×1600 Retina 使用 1440×900 缩放）时会请求 `2880×1800` 并由 Windows 安全回退至 `2560×1600@60Hz`；后续可改为直接读取 `CGDisplayCopyDisplayMode` 物理像素。

## v1.0.0（2026-12-29）

SideSpan 首个正式开源版本（GNU GPL-3.0），通过网线，使 Mac 成为 Windows 的低延迟拓展屏。

### Windows 主机端（`SideSpan.Host` / `SideSpan.Core`）
- **真 WinUI 3 原生桌面应用**：基于 `Microsoft.WindowsAppSDK.WinUI 1.8.260803003` 构建（`MicaBackdrop` 材质、40 px 扩展标题栏、深/浅/跟随系统主题同步、左侧 3 页 `NavigationView`「主页 / 安装 Mac 端 / 维护与诊断」、标准 Win11 圆角 `ContentDialog` 配对与卸载确认弹窗、纯 Win32 `Shell_NotifyIconW` 托盘与原生 `MenuFlyout` 托盘菜单、单实例唤醒、可选开机自启动），配备双端统一的纯扁平经典系统蓝 `#0078D4` 双屏连接图标。
- **极简 5 项根目录与开箱即用**：引入轻量无黑框入口启动器 `SideSpan.exe`，将全部运行时依赖与私有组件收束至 `runtime/`，并直接内置 `3.09 MB` 的 `SideSpan-1.0.0-x86_64.dmg`，在「安装 Mac 端」页面一键开启只读直连下载，免用户手动搜包（底部保留折叠的高级 SSH 推送更新入口，严格只写 `~/Applications`）。
- **便捷维护入口**：主页「通用」新增一键创建/刷新「开始菜单 / 桌面」快捷方式，主页底部内置「关于」信息卡；「维护与诊断」新增安全卸载入口（安装版恢复主屏后调起 `unins000.exe`，便携版执行无残留自清理）。
- **单一显示布局与防鬼屏**：由 Win32 `QueryDisplayConfig` / `SetDisplayConfig`（`SDC_VALIDATE` 预检）统一管理，严格按 `MonitorDevicePath` + EDID 识别虚拟屏（不依赖会跨重启漂移的 `DISPLAY#` 或 `AdapterLuid`），保持主屏原生高刷（基线 `165.04Hz`）；语义化崩溃恢复标记（`recovery-marker.json`）+ `--recover-only` 无图形会话安全清理 + `DWMWA_EXTENDED_FRAME_BOUNDS` 屏外窗口自动拉回。
- **隔离私有 Sunshine 生命周期控制**：独立偏移端口（`48989`、`address_family=both`、`dd_configuration_option=disabled`、`upnp/controller/keyboard/mouse=disabled`）+ DPAPI 加密管理员凭据，零干扰用户原有 Sunshine 配置；完整兼容 Sunshine `2026.1227+`（`307 -> /welcome`、`CSRF + pairing_id` 配对流程、动态 `{GUID}` 解析与持久化缓存、独显直选 `encoder = nvenc`、80 ms 就绪轮询与即时 ACK 推送）。
- **双栈独立 Socket 心跳与有线专属 mDNS**：独立 `AF_INET` + `AF_INET6` 双 UDP Socket（不使用 `DualMode ::`）、网卡插拔热重绑、500 ms 虚拟屏存活巡检、`UnexpectedExit` 毫秒级检测并连发 `vdd_lost x3` 防主屏泄漏，以及仅限直连有线网卡的 `_sidespan._udp.local.` mDNS 广播。
- **单元测试**：`SideSpan.Core.Tests` 48/48 全部通过（0 警告 0 错误）。

### macOS 接收端（`SideSpan.app` / `SideSpanCore`）
- **随系统版本自适应的纯原生界面**：基于纯标准 **SwiftUI 4 + AppKit**（CLT 离线直编，免装完整 Xcode.app），严格保持 `window.appearance = nil`、零硬编码 RGB 卡片色与自绘边框，采用 `NavigationSplitView`、`Form.formStyle(.grouped)`、按需弹出的 4 位 PIN 原生 `.sheet`、官方 SF Symbols、原生 `NSVisualEffectView`（`.hudWindow`）统计浮层及纯扁平单色菜单栏模板图标，可随 macOS 13–26 系统版本自然演进。
- **零依赖静态协议栈与零缓冲硬解**：静态链接 `moonlight-common-c`、定制 `enet`、`nanors` 与 `OpenSSL 3.5.10`（`otool -L` 零 Homebrew 动态库）；VideoToolbox + `AVSampleBufferDisplayLayer` 强制 `kCMSampleAttachmentKey_DisplayImmediately` 零缓冲渲染、`makeBackingLayer()` 无黑边 16:10 全屏，默认偏好 `HEVC 4:4:4 8-bit`（并支持自动回退）。
- **完整应用内配对与安全隔离**：原生实现 5 步 GameStream 配对（免开 Sunshine 网页）、隔离临时钥匙串 PKCS#12 导入（`ss_import_p12_ephemeral` 防 `login.keychain-db` 冲突）、Keychain 持久化（`dev.sidespan.client`）与 fail-closed DER 证书固定；解耦 `hostUuid` 与 Sunshine 内部 `uniqueid` 并动态解析 `"Desktop"` `appId`。
- **P0 防抢跑与零反弹**：严格等待 Windows 心跳确认 `ack(vddActive: true, streamReady: true)` 再发起 `/launch`；收到 `vdd_lost("manual_restore" | "host_stopping")` 时停心跳进入 `.idle`，彻底消除手动恢复主屏后的自动重连反弹；支持全屏快捷键 `⌃⌥⇧Q`（断开）、`⌃⌥⇧R`（刷新解码/IDR）、`⌃⌥⇧S`（性能统计浮层）；严格 ATS（仅开启 `NSAllowsLocalNetworking=true`，构建脚本硬拦截 `NSAllowsArbitraryLoads`）。
- **单元测试**：`SideSpanCoreTests` 49/49 全部通过（0 警告 0 错误）。

### 打包与 GPL-3.0 合规
- Windows 自包含 Inno Setup 安装包（`SideSpan-Setup-1.0.0-x64.exe`，默认 `C:\Program Files\SideSpan`，0 警告 0 错误，非空目录安全卸载加固）与绿色便携包（`SideSpan-Portable-1.0.0-win-x64.zip`），严格白名单零密钥/日志混入，随包提供 `LICENSE`、`THIRD_PARTY_NOTICES.md`、`SUNSHINE_SOURCE_OFFER.txt` 与实测 HTTP 200 的上游对应源码地址。
- macOS 压缩发行包（`SideSpan-1.0.0-x86_64.dmg`），内附扁平 `#0078D4` `AppIcon.icns`、`/Applications` 快捷方式、`首次打开说明.txt`、`LICENSE` 与 `THIRD_PARTY_NOTICES.md`。

### 已知限制
- `v1.0.0` macOS 接收端目前面向 Intel `x86_64`（macOS 13+）；Apple Silicon / Universal2 与 Apple 公证规划在后续版本推进。
- 因采用本地 ad-hoc 签名，macOS 首次启动需通过 Finder「右键 → 打开」放行一次。
- 重启后首次冷启动需探测并缓存虚拟屏的 Sunshine `{GUID}`，耗时会略长；后续热重连约 `8 s` 内即可点亮副屏。
- 测试基线现场未配备第三块实体显示器，多显示器拓扑保护已由单元测试覆盖。
