import AppKit
import AVFoundation
import SideSpanCore

/// Layer-hosting view returning AVSampleBufferDisplayLayer directly for zero-black-bar 16:10 display.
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

/// Dual-mode extended display viewer (Borderless Fullscreen & Resizable Aspect-Ratio Windowed Mode).
/// Owns SleepPreventionGuard so idle display sleep is inhibited strictly while streaming.
/// Hotkeys: Ctrl+Opt+Shift+Q (disconnect), F (toggle fullscreen/windowed), R (flush/IDR), S (stats HUD).
public final class DisplayWindowController: NSWindowController, NSWindowDelegate {
    private let displayEngine: VideoDisplayEngine
    private let sleepGuard = SleepPreventionGuard()
    private let statsLabel = NSTextField(labelWithString: "")
    private let statsHud = NSVisualEffectView()
    private var layerView: DisplayLayerView?
    private var keyMonitor: Any?
    private var statsVisible = false
    private var isPresenting = false
    private var currentMode: DisplayModePreset = .borderlessFullscreen
    private var currentWidth: Int = 2560
    private var currentHeight: Int = 1600

    public var preventSleepEnabled: Bool = true
    public var onDisconnectRequested: (() -> Void)?
    public var onRecoverRequested: (() -> Void)?
    public var onDisplayModeToggled: ((DisplayModePreset) -> Void)?

    public var isSleepAssertionActive: Bool { sleepGuard.isActive }
    public var isSessionPresented: Bool { isPresenting }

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
        win.acceptsMouseMovedEvents = true
        win.isReleasedWhenClosed = false
        super.init(window: win)
        win.delegate = self

        let lv = DisplayLayerView(displayLayer: displayEngine.displayLayer, frame: NSRect(origin: .zero, size: screen.frame.size))
        lv.autoresizingMask = [.width, .height]
        self.layerView = lv
        win.contentView = lv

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
        lv.addSubview(statsHud)

        NSLayoutConstraint.activate([
            statsHud.topAnchor.constraint(equalTo: lv.topAnchor, constant: 18),
            statsHud.trailingAnchor.constraint(equalTo: lv.trailingAnchor, constant: -18),
            statsLabel.topAnchor.constraint(equalTo: statsHud.topAnchor, constant: 8),
            statsLabel.bottomAnchor.constraint(equalTo: statsHud.bottomAnchor, constant: -8),
            statsLabel.leadingAnchor.constraint(equalTo: statsHud.leadingAnchor, constant: 12),
            statsLabel.trailingAnchor.constraint(equalTo: statsHud.trailingAnchor, constant: -12)
        ])
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) not supported") }

    public func present(mode: DisplayModePreset, width: Int, height: Int) {
        currentMode = mode
        currentWidth = max(640, width)
        currentHeight = max(480, height)
        isPresenting = true

        if preventSleepEnabled {
            sleepGuard.acquire(reason: "SideSpan active extended display session")
        } else {
            sleepGuard.release()
        }

        applyPresentationMode(mode)
        installKeyMonitor()
    }

    public func setPreventSleepEnabled(_ enabled: Bool) {
        preventSleepEnabled = enabled
        if isPresenting {
            if enabled {
                sleepGuard.acquire(reason: "SideSpan active extended display session")
            } else {
                sleepGuard.release()
            }
        }
    }

    public func switchDisplayMode(_ mode: DisplayModePreset) {
        currentMode = mode
        guard isPresenting else { return }
        applyPresentationMode(mode)
    }

    public func presentFullscreen() {
        present(mode: .borderlessFullscreen, width: currentWidth, height: currentHeight)
    }

    public func hideDisplay() {
        isPresenting = false
        removeKeyMonitor()
        sleepGuard.release()
        NSApp.presentationOptions = []
        window?.orderOut(nil)
    }

    public func hideFullscreen() {
        hideDisplay()
    }

    public func updateStats(_ stats: StreamStats) {
        statsLabel.stringValue = String(format: "%@ %dx%d | %.1f FPS | RTT %u ms | enq %.2f ms | enc %.2f ms | drop %d",
                                        stats.codecName, stats.width, stats.height, stats.fps,
                                        stats.rttMs, stats.enqueueMs, stats.hostEncodeMs, stats.droppedFrames)
    }

    public func windowShouldClose(_ sender: NSWindow) -> Bool {
        if isPresenting && currentMode == .windowed {
            onDisconnectRequested?()
            return false
        }
        return true
    }

    private func applyPresentationMode(_ mode: DisplayModePreset) {
        guard let win = window else { return }
        let screen = NSScreen.main ?? NSScreen.screens[0]

        if mode == .borderlessFullscreen {
            displayEngine.displayLayer.videoGravity = .resizeAspect
            win.styleMask = [.borderless]
            win.title = "SideSpan"
            win.level = .mainMenu + 1
            win.collectionBehavior = [.fullScreenPrimary, .canJoinAllSpaces]
            win.setFrame(screen.frame, display: true)
            NSApp.presentationOptions = [.hideMenuBar, .hideDock]
        } else {
            NSApp.presentationOptions = []
            displayEngine.displayLayer.videoGravity = .resizeAspect
            win.level = .normal
            win.collectionBehavior = [.managed]
            win.styleMask = [.titled, .closable, .miniaturizable, .resizable]
            win.title = "SideSpan — 扩展副屏 (\(currentWidth)×\(currentHeight))"
            win.aspectRatio = NSSize(width: currentWidth, height: currentHeight)
            win.minSize = NSSize(width: 640, height: 400)

            let vf = screen.visibleFrame
            let targetW = min(vf.width * 0.82, 1120)
            let ratio = CGFloat(currentHeight) / CGFloat(currentWidth)
            let targetH = min(vf.height * 0.82, targetW * ratio)
            let finalW = targetH / ratio
            let x = vf.origin.x + (vf.width - finalW) / 2
            let y = vf.origin.y + (vf.height - targetH) / 2
            win.setFrame(NSRect(x: x, y: y, width: finalW, height: targetH), display: true)
        }

        win.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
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
            case "f":
                let next: DisplayModePreset = (self.currentMode == .borderlessFullscreen) ? .windowed : .borderlessFullscreen
                self.switchDisplayMode(next)
                self.onDisplayModeToggled?(next)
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
        sleepGuard.release()
    }
}
