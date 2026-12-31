import AppKit
import SideSpanCore

/// Native macOS menu bar item (`NSStatusItem`) using a flat monochrome template icon
/// matching the SideSpan dual-screen bridge mark (`isTemplate = true` adapts across macOS 13–26).
public final class MenuBarController: NSObject {
    private let statusItem: NSStatusItem
    private let menu = NSMenu()
    private let statusLineItem = NSMenuItem(title: "状态：待机", action: nil, keyEquivalent: "")
    private let profileLineItem = NSMenuItem(title: "参数：自动 · 60 FPS · 50 Mbps", action: nil, keyEquivalent: "")
    private let connectItem = NSMenuItem(title: "连接副屏", action: #selector(handleConnectToggle), keyEquivalent: "")
    private let autoConnectItem = NSMenuItem(title: "自动连接", action: #selector(handleToggleAutoConnect), keyEquivalent: "")
    private let modeMenu = NSMenu()
    private var modeItems: [DisplayModePreset: NSMenuItem] = [:]
    private let codecMenu = NSMenu()
    private var codecItems: [CodecPreset: NSMenuItem] = [:]
    private var isConnectedOrBusy = false

    public var onConnectRequested: (() -> Void)?
    public var onDisconnectRequested: (() -> Void)?
    public var onOpenStatusWindow: (() -> Void)?
    public var onToggleAutoConnect: ((Bool) -> Void)?
    public var onSelectDisplayMode: ((DisplayModePreset) -> Void)?
    public var onSelectCodec: ((CodecPreset) -> Void)?
    public var onQuitRequested: (() -> Void)?

    public override init() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        super.init()

        if let btn = statusItem.button {
            let img = Self.makeTemplateIcon()
            img.isTemplate = true
            btn.image = img
            btn.toolTip = "SideSpan 扩展副屏"
        }

        statusLineItem.isEnabled = false
        profileLineItem.isEnabled = false
        connectItem.target = self
        autoConnectItem.target = self

        let modeRoot = NSMenuItem(title: "显示模式", action: nil, keyEquivalent: "")
        for mode in DisplayModePreset.allCases {
            let item = NSMenuItem(title: mode.displayName, action: #selector(handleModeSelect(_:)), keyEquivalent: "")
            item.target = self
            item.representedObject = mode.rawValue
            modeItems[mode] = item
            modeMenu.addItem(item)
        }
        modeRoot.submenu = modeMenu

        let codecRoot = NSMenuItem(title: "编码格式", action: nil, keyEquivalent: "")
        for preset in CodecPreset.allCases {
            let item = NSMenuItem(title: preset.displayName, action: #selector(handleCodecSelect(_:)), keyEquivalent: "")
            item.target = self
            item.representedObject = preset.rawValue
            codecItems[preset] = item
            codecMenu.addItem(item)
        }
        codecRoot.submenu = codecMenu

        let openItem = NSMenuItem(title: "打开 SideSpan…", action: #selector(handleOpenWindow), keyEquivalent: ",")
        openItem.target = self

        let aboutItem = NSMenuItem(title: "关于 SideSpan v\(SideSpanVersion.current()) (GPL-3.0)", action: nil, keyEquivalent: "")
        aboutItem.isEnabled = false

        let quitItem = NSMenuItem(title: "退出 SideSpan", action: #selector(handleQuit), keyEquivalent: "q")
        quitItem.target = self

        menu.addItem(statusLineItem)
        menu.addItem(profileLineItem)
        menu.addItem(NSMenuItem.separator())
        menu.addItem(connectItem)
        menu.addItem(autoConnectItem)
        menu.addItem(modeRoot)
        menu.addItem(codecRoot)
        menu.addItem(openItem)
        menu.addItem(NSMenuItem.separator())
        menu.addItem(aboutItem)
        menu.addItem(quitItem)

        statusItem.menu = menu
    }

    private static func makeTemplateIcon() -> NSImage {
        let image = NSImage(size: NSSize(width: 20, height: 16), flipped: true) { _ in
            guard let ctx = NSGraphicsContext.current?.cgContext else { return false }
            ctx.saveGState()
            defer { ctx.restoreGState() }
            ctx.translateBy(x: 10, y: 8)
            ctx.scaleBy(x: 19 / 632, y: 19 / 632)
            ctx.translateBy(x: -512, y: -512)
            let shift = 40 * hypot(102.0, 190.0) / 190
            let blocks: [[(CGFloat, CGFloat, CGFloat)]] = [
                [(196,322,72), (472,322,34), (574,512,34), (472,702,34), (196,702,72)],
                [(472+shift,322,24), (828,322,72), (828,702,72), (472+shift,702,24), (574+shift,512,74)]
            ]
            for (index, block) in blocks.enumerated() {
                let path = CGMutablePath()
                path.move(to: CGPoint(x: (block[0].0 + block[4].0)/2, y: (block[0].1 + block[4].1)/2))
                for (i, v) in block.enumerated() {
                    let next = block[(i + 1) % block.count]
                    path.addArc(tangent1End: CGPoint(x: v.0, y: v.1),
                                tangent2End: CGPoint(x: next.0, y: next.1), radius: v.2)
                }
                path.closeSubpath()
                ctx.addPath(path)
                ctx.setFillColor(NSColor.black.withAlphaComponent(index == 0 ? 1 : 0.45).cgColor)
                ctx.fillPath()
            }
            return true
        }
        image.isTemplate = true
        return image
    }

    public func update(state: ClientState, autoConnect: Bool, codec: CodecPreset, displayMode: DisplayModePreset = .borderlessFullscreen, profileSummary: String = "") {
        isConnectedOrBusy = (state == .streaming || state == .waitingForHostDisplay || state == .pairing || state == .reconnecting)
        let label: String
        switch state {
        case .idle: label = "待机"
        case .discovering: label = "扫描中"
        case .pairing: label = "等待配对 PIN"
        case .waitingForHostDisplay: label = "等待主机点亮副屏"
        case .streaming: label = "正在显示副屏"
        case .sleeping: label = "系统休眠中"
        case .reconnecting: label = "正在重连"
        case .faulted: label = "连接异常"
        }
        statusLineItem.title = "状态：\(label)"
        if !profileSummary.isEmpty {
            profileLineItem.title = "参数：\(profileSummary)"
        }
        connectItem.title = isConnectedOrBusy ? "断开副屏" : "连接副屏"
        autoConnectItem.state = autoConnect ? .on : .off
        for (m, item) in modeItems {
            item.state = (m == displayMode) ? .on : .off
        }
        for (preset, item) in codecItems {
            item.state = (preset == codec) ? .on : .off
        }
    }

    @objc private func handleConnectToggle() {
        if isConnectedOrBusy { onDisconnectRequested?() }
        else { onConnectRequested?() }
    }

    @objc private func handleToggleAutoConnect() {
        onToggleAutoConnect?(autoConnectItem.state != .on)
    }

    @objc private func handleModeSelect(_ sender: NSMenuItem) {
        guard let raw = sender.representedObject as? String, let mode = DisplayModePreset(rawValue: raw) else { return }
        onSelectDisplayMode?(mode)
    }

    @objc private func handleCodecSelect(_ sender: NSMenuItem) {
        guard let raw = sender.representedObject as? String, let preset = CodecPreset(rawValue: raw) else { return }
        onSelectCodec?(preset)
    }

    @objc private func handleOpenWindow() { onOpenStatusWindow?() }
    @objc private func handleQuit() { onQuitRequested?() }
}
