import AppKit
import AVFoundation
import SideSpanCore

/// Layer-hosting view returning AVSampleBufferDisplayLayer directly for zero-black-bar 16:10 fullscreen.
private final class DisplayLayerView: NSView {
    let displayLayer: AVSampleBufferDisplayLayer

    init(displayLayer: AVSampleBufferDisplayLayer, frame: NSRect) {
        self.displayLayer = displayLayer
        super.init(frame: frame)
        self.wantsLayer = true
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) not supported") }

    override func makeBackingLayer() -> CALayer {
        return displayLayer
    }
}

/// Borderless native 16:10 fullscreen viewer with system-native NSVisualEffectView (.hudWindow) stats overlay.
/// Hotkeys: Ctrl+Opt+Shift+Q (disconnect), R (flush/IDR), S (toggle stats HUD).
public final class DisplayWindowController: NSWindowController {
    private let displayEngine: VideoDisplayEngine
    private let statsLabel = NSTextField(labelWithString: "")
    private let statsHud = NSVisualEffectView()
    private var keyMonitor: Any?
    private var statsVisible = false

    public var onDisconnectRequested: (() -> Void)?
    public var onRecoverRequested: (() -> Void)?

    public init(displayEngine: VideoDisplayEngine = .shared) {
        self.displayEngine = displayEngine
        let screen = NSScreen.main ?? NSScreen.screens[0]
        let win = NSWindow(
            contentRect: screen.frame,
            styleMask: [.borderless],
            backing: .buffered,
            defer: false,
            screen: screen
        )
        win.backgroundColor = .black
        win.isOpaque = true
        win.level = .mainMenu + 1
        win.collectionBehavior = [.fullScreenPrimary, .canJoinAllSpaces]
        win.acceptsMouseMovedEvents = true
        super.init(window: win)

        let layerView = DisplayLayerView(displayLayer: displayEngine.displayLayer, frame: NSRect(origin: .zero, size: screen.frame.size))
        layerView.autoresizingMask = [.width, .height]
        win.contentView = layerView

        // Native system HUD material (adapts automatically across macOS 13–26)
        statsHud.material = .hudWindow
        statsHud.blendingMode = .withinWindow
        statsHud.state = .active
        statsHud.wantsLayer = true
        statsHud.layer?.cornerRadius = 10
        statsHud.layer?.masksToBounds = true
        statsHud.isHidden = true
        statsHud.translatesAutoresizingMaskIntoConstraints = false

        statsLabel.font = NSFont.monospacedDigitSystemFont(ofSize: 12, weight: .medium)
        statsLabel.textColor = .labelColor
        statsLabel.translatesAutoresizingMaskIntoConstraints = false
        statsHud.addSubview(statsLabel)
        layerView.addSubview(statsHud)

        NSLayoutConstraint.activate([
            statsHud.topAnchor.constraint(equalTo: layerView.topAnchor, constant: 18),
            statsHud.trailingAnchor.constraint(equalTo: layerView.trailingAnchor, constant: -18),
            statsLabel.topAnchor.constraint(equalTo: statsHud.topAnchor, constant: 8),
            statsLabel.bottomAnchor.constraint(equalTo: statsHud.bottomAnchor, constant: -8),
            statsLabel.leadingAnchor.constraint(equalTo: statsHud.leadingAnchor, constant: 12),
            statsLabel.trailingAnchor.constraint(equalTo: statsHud.trailingAnchor, constant: -12)
        ])
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) not supported") }

    public func presentFullscreen() {
        guard let win = window else { return }
        if let screen = NSScreen.main ?? NSScreen.screens.first {
            win.setFrame(screen.frame, display: true)
        }
        NSApp.presentationOptions = [.hideMenuBar, .hideDock]
        win.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
        installKeyMonitor()
    }

    public func hideFullscreen() {
        removeKeyMonitor()
        NSApp.presentationOptions = []
        window?.orderOut(nil)
    }

    public func updateStats(_ stats: StreamStats) {
        statsLabel.stringValue = String(format: "%@ %dx%d | %.1f FPS | RTT %u ms | enq %.2f ms | enc %.2f ms | drop %d",
                                        stats.codecName, stats.width, stats.height, stats.fps,
                                        stats.rttMs, stats.enqueueMs, stats.hostEncodeMs, stats.droppedFrames)
    }

    private func installKeyMonitor() {
        guard keyMonitor == nil else { return }
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] evt in
            guard let self = self else { return evt }
            let flags = evt.modifierFlags.intersection(.deviceIndependentFlagsMask)
            let want: NSEvent.ModifierFlags = [.control, .option, .shift]
            guard flags == want, let ch = evt.charactersIgnoringModifiers?.lowercased() else { return evt }
            switch ch {
            case "q":
                self.onDisconnectRequested?()
                return nil
            case "r":
                self.onRecoverRequested?()
                return nil
            case "s":
                self.statsVisible.toggle()
                self.statsHud.isHidden = !self.statsVisible
                return nil
            default:
                return evt
            }
        }
    }

    private func removeKeyMonitor() {
        if let m = keyMonitor {
            NSEvent.removeMonitor(m)
            keyMonitor = nil
        }
    }

    deinit {
        removeKeyMonitor()
    }
}
