import AppKit
import SwiftUI
import SideSpanCore

public enum SideSpanNavTab: String, CaseIterable, Identifiable {
    case connect
    case display
    case diagnostics

    public var id: String { rawValue }
    public var title: String {
        switch self {
        case .connect: return "连接"
        case .display: return "显示与画质"
        case .diagnostics: return "诊断与关于"
        }
    }
    public var systemImage: String {
        switch self {
        case .connect: return "cable.connector.horizontal"
        case .display: return "slider.horizontal.3"
        case .diagnostics: return "waveform.path.ecg"
        }
    }
}

public final class SideSpanUIModel: ObservableObject {
    @Published public var selectedTab: SideSpanNavTab = .connect
    @Published public var clientState: ClientState = .idle
    @Published public var statusDetail: String = "等待发现 Windows 主机（_sidespan._udp.local.）"
    @Published public var discoveredHosts: [DiscoveredHost] = []
    @Published public var manualAddress: String = ""
    @Published public var isManualExpanded: Bool = false

    @Published public var isPairingSheetPresented: Bool = false
    @Published public var pairingPin: String = ""
    @Published public var pairingHostLabel: String = ""
    @Published public var pairingFingerprint: String = ""

    @Published public var codecPreset: CodecPreset = .hevc444
    @Published public var autoConnect: Bool = false
    @Published public var lastStats: StreamStats? = nil
    @Published public var isResetAlertPresented: Bool = false

    public var onConnectHost: ((DiscoveredHost) -> Void)?
    public var onConnectBest: (() -> Void)?
    public var onDisconnect: (() -> Void)?
    public var onConnectManual: ((String) -> Void)?
    public var onCancelPairing: (() -> Void)?
    public var onChangeCodec: ((CodecPreset) -> Void)?
    public var onToggleAutoConnect: ((Bool) -> Void)?
    public var onExportLogs: (() -> Void)?
    public var onResetPairing: (() -> Void)?

    public init() {}

    public var isBusyOrConnected: Bool {
        clientState == .streaming || clientState == .waitingForHostDisplay || clientState == .pairing || clientState == .reconnecting
    }

    public var statusTitle: String {
        switch clientState {
        case .idle: return "已断开"
        case .discovering: return "正在发现 Windows 主机"
        case .pairing: return "等待 Windows 输入配对码"
        case .waitingForHostDisplay: return "等待主机点亮扩展屏"
        case .streaming: return "扩展副屏运行中"
        case .sleeping: return "系统休眠中"
        case .reconnecting: return "正在重连…"
        case .faulted: return "连接异常"
        }
    }

    public var statusSymbol: String {
        switch clientState {
        case .idle, .sleeping: return "display"
        case .discovering: return "antenna.radiowaves.left.and.right"
        case .pairing, .waitingForHostDisplay, .reconnecting: return "arrow.triangle.2.circlepath"
        case .streaming: return "checkmark.circle.fill"
        case .faulted: return "exclamationmark.triangle.fill"
        }
    }

    public var statusColor: Color {
        switch clientState {
        case .idle, .sleeping: return .secondary
        case .discovering: return .accentColor
        case .pairing, .waitingForHostDisplay, .reconnecting: return .orange
        case .streaming: return .green
        case .faulted: return .red
        }
    }
}

/// Pure standard SwiftUI 4 + macOS system-adaptive root view.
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
            .navigationSplitViewColumnWidth(min: 170, ideal: 195, max: 230)
        } detail: {
            switch model.selectedTab {
            case .connect:
                ConnectPageView(model: model)
            case .display:
                DisplaySettingsPageView(model: model)
            case .diagnostics:
                DiagnosticsPageView(model: model)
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
    }
}

private struct ConnectPageView: View {
    @ObservedObject var model: SideSpanUIModel

    var body: some View {
        Form {
            Section("当前状态") {
                HStack(alignment: .center, spacing: 12) {
                    Image(systemName: model.statusSymbol)
                        .font(.system(size: 24, weight: .medium))
                        .foregroundStyle(model.statusColor)
                        .frame(width: 30)

                    VStack(alignment: .leading, spacing: 3) {
                        Text(model.statusTitle)
                            .font(.headline)
                        Text(model.statusDetail)
                            .font(.callout)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }

                    Spacer(minLength: 12)

                    if model.isBusyOrConnected {
                        Button("断开副屏") {
                            model.onDisconnect?()
                        }
                        .buttonStyle(.bordered)
                    } else {
                        Button("连接副屏") {
                            model.onConnectBest?()
                        }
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
                            }

                            Spacer()

                            Button("连接") {
                                model.onConnectHost?(host)
                            }
                            .buttonStyle(.bordered)
                        }
                        .padding(.vertical, 2)
                    }
                }
            }

            Section("手动连接") {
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

private struct DisplaySettingsPageView: View {
    @ObservedObject var model: SideSpanUIModel

    var body: some View {
        Form {
            Section("视频编码") {
                Picker("画质预设", selection: Binding(
                    get: { model.codecPreset },
                    set: { preset in
                        model.codecPreset = preset
                        model.onChangeCodec?(preset)
                    }
                )) {
                    ForEach(CodecPreset.allCases, id: \.self) { preset in
                        Text(preset.displayName).tag(preset)
                    }
                }
            }

            Section("连接行为") {
                Toggle("发现已配对主机时自动连接", isOn: Binding(
                    get: { model.autoConnect },
                    set: { val in
                        model.autoConnect = val
                        model.onToggleAutoConnect?(val)
                    }
                ))
            }

            Section("全屏快捷键") {
                LabeledContent("断开扩展屏并返回") {
                    Text("⌃⌥⇧Q").font(.body.monospaced()).foregroundStyle(.secondary)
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
        .navigationTitle("显示与画质")
    }
}

private struct DiagnosticsPageView: View {
    @ObservedObject var model: SideSpanUIModel

    var body: some View {
        Form {
            Section("实时指标") {
                if let s = model.lastStats {
                    LabeledContent("编码格式", value: s.codecName)
                    LabeledContent("分辨率与帧率", value: String(format: "%d×%d · %.1f FPS", s.width, s.height, s.fps))
                    LabeledContent("网络往返延迟 (RTT)", value: "\(s.rttMs) ms")
                    LabeledContent("解码入队耗时", value: String(format: "%.2f ms", s.enqueueMs))
                    LabeledContent("丢帧计数", value: "\(s.droppedFrames)")
                } else {
                    Text("暂未开始串流")
                        .foregroundStyle(.secondary)
                }
            }

            Section("维护") {
                LabeledContent("诊断日志（自动脱敏）") {
                    Button("导出脱敏日志") {
                        model.onExportLogs?()
                    }
                }
                LabeledContent("本地配对凭据") {
                    Button("重置配对记录", role: .destructive) {
                        model.isResetAlertPresented = true
                    }
                }
            }

            Section("关于 SideSpan") {
                LabeledContent("版本", value: "v\(SideSpanVersion.current())")
                LabeledContent("开源协议", value: "GNU GPL-3.0")
                LabeledContent("第三方组件声明", value: "见 THIRD_PARTY_NOTICES.md")
            }
        }
        .formStyle(.grouped)
        .navigationTitle("诊断与关于")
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
public final class StatusAndPairingWindowController: NSWindowController {
    public let model = SideSpanUIModel()
    private let hostingController: NSHostingController<SideSpanMainView>

    public var onConnectHost: ((DiscoveredHost) -> Void)? {
        didSet { model.onConnectHost = onConnectHost }
    }
    public var onConnectBest: (() -> Void)? {
        didSet { model.onConnectBest = onConnectBest }
    }
    public var onDisconnect: (() -> Void)? {
        didSet { model.onDisconnect = onDisconnect }
    }
    public var onConnectManual: ((String) -> Void)? {
        didSet { model.onConnectManual = onConnectManual }
    }
    public var onCancelPairing: (() -> Void)? {
        didSet { model.onCancelPairing = onCancelPairing }
    }
    public var onChangeCodec: ((CodecPreset) -> Void)? {
        didSet { model.onChangeCodec = onChangeCodec }
    }
    public var onToggleAutoConnect: ((Bool) -> Void)? {
        didSet { model.onToggleAutoConnect = onToggleAutoConnect }
    }
    public var onExportLogs: (() -> Void)? {
        didSet { model.onExportLogs = onExportLogs }
    }
    public var onResetPairing: (() -> Void)? {
        didSet { model.onResetPairing = onResetPairing }
    }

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
        // MUST stay nil so appearance tracks macOS 13–26 system Light/Dark/accent/glass automatically.
        win.appearance = nil
        win.contentViewController = hostingController
        win.setContentSize(NSSize(width: 780, height: 640))
        win.center()
        super.init(window: win)
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) not supported") }

    public func updateStatus(state: ClientState, detail: String) {
        model.clientState = state
        model.statusDetail = detail
    }

    public func updateHosts(_ hosts: [DiscoveredHost]) {
        model.discoveredHosts = hosts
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

    public func updatePreferences(codec: CodecPreset, autoConnect: Bool) {
        model.codecPreset = codec
        model.autoConnect = autoConnect
    }

    public func updateStats(_ stats: StreamStats) {
        model.lastStats = stats
    }

    public func applyPreviewData() {
        model.clientState = .discovering
        model.statusDetail = "已通过有线直连 en7 发现 Y7000P（耗时 1.8 ms）"
        model.discoveredHosts = [
            DiscoveredHost(
                serviceName: "Y7000P", interfaceName: "en7", interfaceType: "wiredEthernet",
                isWiredEthernet: true, ipv4: "192.168.88.1", ipv6LinkLocal: "fe80::93da:d860:8c52:19ba%en7",
                httpPort: 48989, httpsPort: 48984, hbPort: 48995, uuid: "SAMPLE-HOST-UUID", discoverMs: 1.8
            )
        ]
        model.manualAddress = "fe80::93da:d860:8c52:19ba%en7"
        model.codecPreset = .hevc444
        model.autoConnect = true
        model.lastStats = StreamStats(
            fps: 59.9, enqueueMs: 0.21, netAssembleMs: 0.34, hostEncodeMs: 4.80,
            rttMs: 1, rttVarianceMs: 0, droppedFrames: 0, codecName: "HEVC 4:4:4 8b", width: 2560, height: 1600
        )
    }
}
