import AppKit
import SwiftUI
import SideSpanCore

public enum SideSpanNavTab: String, CaseIterable, Identifiable {
    case connect
    case display
    case general
    case maintenance
    case about

    public var id: String { rawValue }
    public var title: String {
        switch self {
        case .connect: return "连接"
        case .display: return "显示"
        case .general: return "通用"
        case .maintenance: return "维护与诊断"
        case .about: return "关于"
        }
    }
    public var systemImage: String {
        switch self {
        case .connect: return "cable.connector.horizontal"
        case .display: return "display"
        case .general: return "gearshape"
        case .maintenance: return "wrench.and.screwdriver"
        case .about: return "info.circle"
        }
    }
}

public final class SideSpanUIModel: ObservableObject {
    @Published public var selectedTab: SideSpanNavTab = .connect
    @Published public var clientState: ClientState = .idle
    @Published public var statusDetail: String = "直连有线口自动发现中"
    @Published public var networkSummaryDetail: String = "暂无已连接主机信息"
    @Published public var negotiatedModeLabel: String = ""
    @Published public var discoveredHosts: [DiscoveredHost] = []
    @Published public var manualAddress: String = ""
    @Published public var isManualExpanded: Bool = false

    @Published public var isPairingSheetPresented: Bool = false
    @Published public var pairingPin: String = ""
    @Published public var pairingHostLabel: String = ""
    @Published public var pairingFingerprint: String = ""

    @Published public var resolutionPreset: ResolutionPreset = .auto
    @Published public var frameRatePreset: FrameRatePreset = .fps60
    @Published public var bitratePreset: BitratePreset = .mbps50
    @Published public var codecPreset: CodecPreset = .hevc444
    @Published public var displayModePreset: DisplayModePreset = .borderlessFullscreen
    @Published public var preventSleepWhileStreaming: Bool = true
    @Published public var autoConnect: Bool = true

    @Published public var lastStats: StreamStats? = nil
    @Published public var isResetAlertPresented: Bool = false
    @Published public var copyFeedbackText: String? = nil

    @Published public var isCheckingUpdate: Bool = false
    @Published public var updateMessage: String? = nil
    @Published public var updateReleaseUrl: String? = nil
    @Published public var isUpdateAlertPresented: Bool = false

    public var onConnectHost: ((DiscoveredHost) -> Void)?
    public var onConnectBest: (() -> Void)?
    public var onDisconnect: (() -> Void)?
    public var onConnectManual: ((String) -> Void)?
    public var onCancelPairing: (() -> Void)?
    public var onChangeResolution: ((ResolutionPreset) -> Void)?
    public var onChangeFrameRate: ((FrameRatePreset) -> Void)?
    public var onChangeBitrate: ((BitratePreset) -> Void)?
    public var onChangeCodec: ((CodecPreset) -> Void)?
    public var onChangeDisplayMode: ((DisplayModePreset) -> Void)?
    public var onTogglePreventSleep: ((Bool) -> Void)?
    public var onToggleAutoConnect: ((Bool) -> Void)?
    public var onCopyDiagnostics: (() -> Void)?
    public var onExportLogs: (() -> Void)?
    public var onResetPairing: (() -> Void)?
    public var onCheckUpdate: (() -> Void)?
    public var onOpenReleaseUrl: ((String) -> Void)?
    public var onQuitRequested: (() -> Void)?

    public init() {}

    public var isBusyOrConnected: Bool {
        clientState == .streaming || clientState == .waitingForHostDisplay || clientState == .pairing || clientState == .reconnecting
    }

    public var statusTitle: String {
        switch clientState {
        case .idle: return "等待连接"
        case .discovering: return "正在发现主机"
        case .pairing: return "等待配对码"
        case .waitingForHostDisplay: return "正在准备副屏"
        case .streaming: return "扩展副屏运行中"
        case .sleeping: return "系统休眠中"
        case .reconnecting: return "正在重连…"
        case .faulted: return "连接异常"
        }
    }

    public var statusBadgeSymbol: String {
        switch clientState {
        case .idle, .streaming: return "checkmark.circle.fill"
        case .discovering: return "antenna.radiowaves.left.and.right"
        case .pairing, .waitingForHostDisplay, .reconnecting, .sleeping: return "clock.fill"
        case .faulted: return "exclamationmark.triangle.fill"
        }
    }

    public var statusBadgeColor: Color {
        switch clientState {
        case .idle, .streaming: return .green
        case .discovering: return .accentColor
        case .pairing, .waitingForHostDisplay, .reconnecting, .sleeping: return .orange
        case .faulted: return .red
        }
    }
}

/// Pure standard SwiftUI 4 + macOS system-adaptive root view (5 symmetric tabs).
/// ZERO hardcoded colors, borders, or NSAppearance — automatically evolves from macOS 13–15 to macOS 26.
public struct SideSpanMainView: View {
    @ObservedObject var model: SideSpanUIModel

    public init(model: SideSpanUIModel) {
        self.model = model
    }

    public var body: some View {
        NavigationSplitView {
            List(SideSpanNavTab.allCases, selection: Binding(
                get: { model.selectedTab },
                set: { if let t = $0 { model.selectedTab = t } }
            )) { tab in
                Label(tab.title, systemImage: tab.systemImage)
                    .tag(tab)
            }
            .listStyle(.sidebar)
            .navigationSplitViewColumnWidth(min: 175, ideal: 200, max: 230)
        } detail: {
            switch model.selectedTab {
            case .connect:
                ConnectPageView(model: model)
            case .display:
                DisplayPageView(model: model)
            case .general:
                GeneralPageView(model: model)
            case .maintenance:
                MaintenancePageView(model: model)
            case .about:
                AboutPageView(model: model)
            }
        }
        .sheet(isPresented: $model.isPairingSheetPresented) {
            PairingSheetView(model: model)
        }
        .alert("重置配对记录？", isPresented: $model.isResetAlertPresented) {
            Button("重置", role: .destructive) { model.onResetPairing?() }
            Button("取消", role: .cancel) {}
        } message: {
            Text("将清除本地钥匙串中的主机配对凭据，下次连接需要重新输入 4 位 PIN。")
        }
        .alert("发现新版本", isPresented: $model.isUpdateAlertPresented) {
            if let url = model.updateReleaseUrl, !url.isEmpty {
                Button("打开发布页") { model.onOpenReleaseUrl?(url) }
            }
            Button("关闭", role: .cancel) {}
        } message: {
            Text(model.updateMessage ?? "")
        }
    }
}

private struct ConnectPageView: View {
    @ObservedObject var model: SideSpanUIModel

    var body: some View {
        Form {
            Section {
                HStack(alignment: .center, spacing: 14) {
                    Image(systemName: "display.2")
                        .font(.system(size: 24, weight: .regular))
                        .foregroundStyle(.secondary)
                        .frame(width: 30)

                    // Strictly <= 3 concise single-line rows
                    VStack(alignment: .leading, spacing: 3) {
                        Text("扩展副屏")
                            .font(.headline)
                        HStack(spacing: 6) {
                            Image(systemName: model.statusBadgeSymbol)
                                .font(.caption)
                                .foregroundStyle(model.statusBadgeColor)
                            Text(model.statusTitle)
                                .font(.subheadline.weight(.medium))
                                .lineLimit(1)
                            if !model.negotiatedModeLabel.isEmpty {
                                Text(model.negotiatedModeLabel)
                                    .font(.caption)
                                    .foregroundStyle(.secondary)
                                    .lineLimit(1)
                            }
                        }
                        Text(model.statusDetail)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                            .truncationMode(.tail)
                    }

                    Spacer(minLength: 12)

                    if model.isBusyOrConnected {
                        Button("断开副屏") { model.onDisconnect?() }
                            .buttonStyle(.bordered)
                    } else {
                        Button("连接副屏") { model.onConnectBest?() }
                            .buttonStyle(.borderedProminent)
                            .disabled(model.discoveredHosts.isEmpty && model.manualAddress.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }
                }
                .padding(.vertical, 4)
            }

            Section("已发现 Windows 主机") {
                if model.discoveredHosts.isEmpty {
                    HStack(spacing: 10) {
                        ProgressView()
                            .controlSize(.small)
                        Text("正在通过直连千兆网口扫描 _sidespan._udp.local. …")
                            .foregroundStyle(.secondary)
                    }
                    .padding(.vertical, 4)
                } else {
                    ForEach(model.discoveredHosts, id: \.serviceName) { host in
                        HStack(spacing: 10) {
                            Image(systemName: "desktopcomputer")
                                .foregroundStyle(.secondary)
                                .frame(width: 22)

                            VStack(alignment: .leading, spacing: 2) {
                                HStack(spacing: 6) {
                                    Text(host.serviceName)
                                        .fontWeight(.medium)
                                    Text(host.isWiredEthernet ? "有线 \(host.interfaceName)" : "Wi-Fi \(host.interfaceName)")
                                        .font(.caption)
                                        .foregroundStyle(.secondary)
                                }
                                Text(host.preferredAddress ?? "")
                                    .font(.caption.monospaced())
                                    .foregroundStyle(.secondary)
                                    .lineLimit(1)
                            }

                            Spacer()

                            Button("连接") { model.onConnectHost?(host) }
                                .buttonStyle(.bordered)
                        }
                        .padding(.vertical, 2)
                    }
                }
            }

            Section("连接选项") {
                Toggle("发现已配对主机时自动连接", isOn: Binding(
                    get: { model.autoConnect },
                    set: { val in
                        model.autoConnect = val
                        model.onToggleAutoConnect?(val)
                    }
                ))

                DisclosureGroup("手动输入主机地址（兜底）", isExpanded: $model.isManualExpanded) {
                    HStack(spacing: 8) {
                        TextField("例如 fe80::...%en7 或 192.168.88.1", text: $model.manualAddress)
                            .textFieldStyle(.roundedBorder)
                            .font(.body.monospaced())
                            .onSubmit { triggerManual() }
                        Button("连接") { triggerManual() }
                            .buttonStyle(.bordered)
                            .disabled(model.manualAddress.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }
                    .padding(.top, 6)
                }
            }
        }
        .formStyle(.grouped)
        .navigationTitle("连接")
    }

    private func triggerManual() {
        let addr = model.manualAddress.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !addr.isEmpty else { return }
        model.onConnectManual?(addr)
    }
}

private struct DisplayPageView: View {
    @ObservedObject var model: SideSpanUIModel

    var body: some View {
        Form {
            Section {
                Picker("分辨率", selection: Binding(
                    get: { model.resolutionPreset },
                    set: { v in
                        model.resolutionPreset = v
                        model.onChangeResolution?(v)
                    }
                )) {
                    ForEach(ResolutionPreset.allCases, id: \.self) { p in
                        Text(p.displayName).tag(p)
                    }
                }

                Picker("帧率（FPS）", selection: Binding(
                    get: { model.frameRatePreset },
                    set: { v in
                        model.frameRatePreset = v
                        model.onChangeFrameRate?(v)
                    }
                )) {
                    ForEach(FrameRatePreset.allCases, id: \.self) { p in
                        Text(p.displayName).tag(p)
                    }
                }

                Picker("比特率", selection: Binding(
                    get: { model.bitratePreset },
                    set: { v in
                        model.bitratePreset = v
                        model.onChangeBitrate?(v)
                    }
                )) {
                    ForEach(BitratePreset.allCases, id: \.self) { p in
                        Text(p.displayName).tag(p)
                    }
                }

                Picker("编码格式", selection: Binding(
                    get: { model.codecPreset },
                    set: { v in
                        model.codecPreset = v
                        model.onChangeCodec?(v)
                    }
                )) {
                    ForEach(CodecPreset.allCases, id: \.self) { p in
                        Text(p.displayName).tag(p)
                    }
                }

                Picker("显示模式", selection: Binding(
                    get: { model.displayModePreset },
                    set: { v in
                        model.displayModePreset = v
                        model.onChangeDisplayMode?(v)
                    }
                )) {
                    ForEach(DisplayModePreset.allCases, id: \.self) { m in
                        Text(m.displayName).tag(m)
                    }
                }
            } header: {
                Text("画面与传输参数")
            } footer: {
                Text("分辨率/帧率/比特率/编码修改将在下次连接生效；若虚拟屏驱动未配置该档位会自动安全回退。显示模式可随时通过 ⌃⌥⇧F 即时切换。")
            }

            Section("快捷键") {
                LabeledContent("断开副屏并返回") {
                    Text("⌃⌥⇧Q").font(.body.monospaced()).foregroundStyle(.secondary)
                }
                LabeledContent("切换全屏 / 窗口模式") {
                    Text("⌃⌥⇧F").font(.body.monospaced()).foregroundStyle(.secondary)
                }
                LabeledContent("刷新解码 / 请求关键帧") {
                    Text("⌃⌥⇧R").font(.body.monospaced()).foregroundStyle(.secondary)
                }
                LabeledContent("开关性能统计浮层") {
                    Text("⌃⌥⇧S").font(.body.monospaced()).foregroundStyle(.secondary)
                }
            }
        }
        .formStyle(.grouped)
        .navigationTitle("显示")
    }
}

private struct GeneralPageView: View {
    @ObservedObject var model: SideSpanUIModel

    var body: some View {
        Form {
            Section {
                Toggle("副屏期间防止自动熄屏", isOn: Binding(
                    get: { model.preventSleepWhileStreaming },
                    set: { val in
                        model.preventSleepWhileStreaming = val
                        model.onTogglePreventSleep?(val)
                    }
                ))
            } header: {
                Text("电源与屏幕")
            } footer: {
                Text("仅在副屏连接运行期间阻止系统空闲自动熄屏与屏保；断开、待机或合盖休眠时立即释放，不影响正常合盖睡眠。")
            }

            Section("窗口与后台驻留") {
                LabeledContent("关闭主窗口") {
                    Text("驻留程序坞与菜单栏")
                        .foregroundStyle(.secondary)
                }
                LabeledContent("唤回主窗口") {
                    Text("点击程序坞图标或顶部菜单栏")
                        .foregroundStyle(.secondary)
                }
                LabeledContent("外观风格") {
                    Text("跟随 macOS 系统外观")
                        .foregroundStyle(.secondary)
                }
            }
        }
        .formStyle(.grouped)
        .navigationTitle("通用")
    }
}

private struct MaintenancePageView: View {
    @ObservedObject var model: SideSpanUIModel

    var body: some View {
        Form {
            Section("运行与实时指标") {
                if let s = model.lastStats {
                    LabeledContent("编码格式", value: s.codecName)
                    LabeledContent("协商分辨率与帧率", value: String(format: "%d×%d · %.1f FPS", s.width, s.height, s.fps))
                    LabeledContent("网络往返延迟 (RTT)", value: "\(s.rttMs) ms")
                    LabeledContent("解码入队耗时", value: String(format: "%.2f ms", s.enqueueMs))
                    LabeledContent("丢帧计数", value: "\(s.droppedFrames)")
                } else {
                    Text("暂未开始串流")
                        .foregroundStyle(.secondary)
                }

                LabeledContent("直连网络详情") {
                    Text(model.networkSummaryDetail)
                        .font(.caption.monospaced())
                        .foregroundStyle(.secondary)
                        .lineLimit(2)
                        .multilineTextAlignment(.trailing)
                }

                LabeledContent("诊断摘要") {
                    HStack(spacing: 8) {
                        if let tip = model.copyFeedbackText {
                            Text(tip).font(.caption).foregroundStyle(.secondary)
                        }
                        Button("复制诊断摘要") { model.onCopyDiagnostics?() }
                    }
                }
            }

            Section("故障诊断") {
                LabeledContent("诊断日志（自动脱敏）") {
                    Button("导出脱敏日志") { model.onExportLogs?() }
                }
                LabeledContent("本地配对凭据") {
                    Button("重置配对记录", role: .destructive) { model.isResetAlertPresented = true }
                }
            }

            Section("退出程序") {
                LabeledContent("关闭主窗默认驻留后台") {
                    Button("彻底退出 SideSpan") { model.onQuitRequested?() }
                }
            }
        }
        .formStyle(.grouped)
        .navigationTitle("维护与诊断")
    }
}

private struct AboutPageView: View {
    @ObservedObject var model: SideSpanUIModel

    var body: some View {
        Form {
            Section {
                HStack(alignment: .center, spacing: 14) {
                    Image(systemName: "info.circle")
                        .font(.system(size: 24, weight: .regular))
                        .foregroundStyle(.secondary)
                        .frame(width: 30)

                    VStack(alignment: .leading, spacing: 3) {
                        Text("SideSpan")
                            .font(.headline)
                        Text("通过网线，使 Mac 成为 Windows 的低延迟拓展屏")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                        Text("GNU General Public License v3.0 (GPL-3.0) · 第三方声明见 THIRD_PARTY_NOTICES.md")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }

                    Spacer(minLength: 12)

                    Text("v\(SideSpanVersion.current())")
                        .font(.headline)
                        .foregroundStyle(.secondary)

                    Button(model.isCheckingUpdate ? "检查中…" : "检查更新") {
                        model.onCheckUpdate?()
                    }
                    .buttonStyle(.bordered)
                    .disabled(model.isCheckingUpdate)
                }
                .padding(.vertical, 6)

                if let msg = model.updateMessage, !model.isUpdateAlertPresented {
                    HStack(spacing: 8) {
                        Text(msg)
                            .font(.callout)
                            .foregroundStyle(.secondary)
                        Spacer()
                        if let url = model.updateReleaseUrl, !url.isEmpty {
                            Button("打开发布页") { model.onOpenReleaseUrl?(url) }
                                .buttonStyle(.link)
                        }
                    }
                }
            }
        }
        .formStyle(.grouped)
        .navigationTitle("关于")
    }
}

struct PairingSheetView: View {
    @ObservedObject var model: SideSpanUIModel

    var body: some View {
        VStack(spacing: 16) {
            Image(systemName: "lock.shield")
                .font(.system(size: 32))
                .foregroundStyle(Color.accentColor)

            Text("首次配对 \(model.pairingHostLabel)")
                .font(.title3.weight(.semibold))

            Text("请在 Windows 端 SideSpan「配对 Mac」弹窗中输入下方 4 位配对码")
                .font(.callout)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
                .fixedSize(horizontal: false, vertical: true)

            Text(model.pairingPin.map { String($0) }.joined(separator: "  "))
                .font(.system(size: 38, weight: .bold, design: .monospaced))
                .padding(.vertical, 8)
                .padding(.horizontal, 20)

            Text("主机身份：\(model.pairingFingerprint)")
                .font(.caption.monospaced())
                .foregroundStyle(.secondary)
                .lineLimit(1)
                .truncationMode(.middle)

            HStack {
                Spacer()
                Button("取消配对") {
                    model.onCancelPairing?()
                    model.isPairingSheetPresented = false
                }
                .keyboardShortcut(.cancelAction)
            }
            .padding(.top, 4)
        }
        .padding(24)
        .frame(width: 440)
    }
}

/// Hosts the pure system-adaptive SwiftUI interface inside a standard macOS NSWindow.
/// CRITICAL: `window.appearance` is strictly kept `nil` so macOS 13–26 controls appearance natively.
public final class StatusAndPairingWindowController: NSWindowController, NSWindowDelegate {
    public let model = SideSpanUIModel()
    private let hostingController: NSHostingController<SideSpanMainView>

    public var onConnectHost: ((DiscoveredHost) -> Void)? { didSet { model.onConnectHost = onConnectHost } }
    public var onConnectBest: (() -> Void)? { didSet { model.onConnectBest = onConnectBest } }
    public var onDisconnect: (() -> Void)? { didSet { model.onDisconnect = onDisconnect } }
    public var onConnectManual: ((String) -> Void)? { didSet { model.onConnectManual = onConnectManual } }
    public var onCancelPairing: (() -> Void)? { didSet { model.onCancelPairing = onCancelPairing } }
    public var onChangeResolution: ((ResolutionPreset) -> Void)? { didSet { model.onChangeResolution = onChangeResolution } }
    public var onChangeFrameRate: ((FrameRatePreset) -> Void)? { didSet { model.onChangeFrameRate = onChangeFrameRate } }
    public var onChangeBitrate: ((BitratePreset) -> Void)? { didSet { model.onChangeBitrate = onChangeBitrate } }
    public var onChangeCodec: ((CodecPreset) -> Void)? { didSet { model.onChangeCodec = onChangeCodec } }
    public var onChangeDisplayMode: ((DisplayModePreset) -> Void)? { didSet { model.onChangeDisplayMode = onChangeDisplayMode } }
    public var onTogglePreventSleep: ((Bool) -> Void)? { didSet { model.onTogglePreventSleep = onTogglePreventSleep } }
    public var onToggleAutoConnect: ((Bool) -> Void)? { didSet { model.onToggleAutoConnect = onToggleAutoConnect } }
    public var onCopyDiagnostics: (() -> Void)? { didSet { model.onCopyDiagnostics = onCopyDiagnostics } }
    public var onExportLogs: (() -> Void)? { didSet { model.onExportLogs = onExportLogs } }
    public var onResetPairing: (() -> Void)? { didSet { model.onResetPairing = onResetPairing } }
    public var onCheckUpdate: (() -> Void)? { didSet { model.onCheckUpdate = onCheckUpdate } }
    public var onOpenReleaseUrl: ((String) -> Void)? { didSet { model.onOpenReleaseUrl = onOpenReleaseUrl } }
    public var onQuitRequested: (() -> Void)? { didSet { model.onQuitRequested = onQuitRequested } }

    public init() {
        let rootView = SideSpanMainView(model: model)
        hostingController = NSHostingController(rootView: rootView)
        if #available(macOS 13.0, *) {
            hostingController.sizingOptions = []
        }

        let win = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 780, height: 640),
            styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )
        win.title = "SideSpan"
        win.toolbarStyle = .unified
        win.minSize = NSSize(width: 680, height: 520)
        win.isReleasedWhenClosed = false
        // MUST stay nil so appearance tracks macOS 13–26 system Light/Dark/accent/glass automatically.
        win.appearance = nil
        win.contentViewController = hostingController
        win.setContentSize(NSSize(width: 780, height: 640))
        win.center()
        super.init(window: win)
        win.delegate = self
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) not supported") }

    // Clicking red close button hides window and keeps Dock/MenuBar + discovery alive.
    public func windowShouldClose(_ sender: NSWindow) -> Bool {
        sender.orderOut(nil)
        return false
    }

    public func updateStatus(state: ClientState, detail: String, modeLabel: String = "") {
        model.clientState = state
        model.statusDetail = detail
        if !modeLabel.isEmpty { model.negotiatedModeLabel = modeLabel }
        else if state == .idle || state == .discovering { model.negotiatedModeLabel = "" }
    }

    public func updateHosts(_ hosts: [DiscoveredHost]) {
        model.discoveredHosts = hosts
        if let first = hosts.first {
            let v6 = first.ipv6LinkLocal ?? "无"
            let v4 = first.ipv4 ?? "无"
            model.networkSummaryDetail = "\(first.serviceName) [\(first.interfaceName)] · IPv4 \(v4) · IPv6 \(v6)"
        }
    }

    public func showPairingPin(_ pin: String, hostLabel: String, fingerprint: String) {
        model.pairingPin = pin
        model.pairingHostLabel = hostLabel
        model.pairingFingerprint = fingerprint
        model.isPairingSheetPresented = true
    }

    public func clearPairingPin() {
        model.isPairingSheetPresented = false
        model.pairingPin = ""
    }

    public func updatePreferences(prefs: AppPreferences) {
        model.resolutionPreset = prefs.resolutionPreset
        model.frameRatePreset = prefs.frameRatePreset
        model.bitratePreset = prefs.bitratePreset
        model.codecPreset = prefs.codecPreset
        model.displayModePreset = prefs.displayModePreset
        model.preventSleepWhileStreaming = prefs.preventSleepWhileStreaming
        model.autoConnect = prefs.autoConnect
    }

    public func updateStats(_ stats: StreamStats) {
        model.lastStats = stats
    }

    public func applyPreviewData() {
        model.clientState = .idle
        model.negotiatedModeLabel = "2560×1600 @ 60Hz"
        model.statusDetail = "有线 en7 · 已发现 Y7000P"
        model.networkSummaryDetail = "Y7000P [有线 en7] · IPv4 192.168.88.1 · IPv6 fe80::93da:d860:8c52:19ba%en7"
        model.discoveredHosts = [
            DiscoveredHost(
                serviceName: "Y7000P", interfaceName: "en7", interfaceType: "wiredEthernet",
                isWiredEthernet: true, ipv4: "192.168.88.1", ipv6LinkLocal: "fe80::93da:d860:8c52:19ba%en7",
                httpPort: 48989, httpsPort: 48984, hbPort: 48995, uuid: "SAMPLE-HOST-UUID", discoverMs: 1.8
            )
        ]
        model.manualAddress = "fe80::93da:d860:8c52:19ba%en7"
        model.resolutionPreset = .auto
        model.frameRatePreset = .fps60
        model.bitratePreset = .mbps50
        model.codecPreset = .hevc444
        model.displayModePreset = .borderlessFullscreen
        model.preventSleepWhileStreaming = true
        model.autoConnect = true
        model.lastStats = StreamStats(
            fps: 59.9, enqueueMs: 0.21, netAssembleMs: 0.34, hostEncodeMs: 4.80,
            rttMs: 1, rttVarianceMs: 0, droppedFrames: 0, codecName: "HEVC 4:4:4 8b", width: 2560, height: 1600
        )
    }
}
