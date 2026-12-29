import AppKit
import Foundation
import SwiftUI
import CMoonlightBridge
import SideSpanCore

final class SideSpanAppDelegate: NSObject, NSApplicationDelegate {
    private let logger: DiagnosticLogger
    private let prefs: PreferencesStore
    private let pairing: PairingStore
    private let discovery: DiscoveryService
    private let heartbeat = HeartbeatSessionClient(timeoutMs: 4000, intervalMs: 1000)
    private let displayEngine = VideoDisplayEngine.shared

    private var menuBar: MenuBarController!
    private var statusWindow: StatusAndPairingWindowController!
    private var displayWindow: DisplayWindowController!
    private var coordinator: SessionCoordinator!

    private var discoveredHosts: [DiscoveredHost] = []
    private var streamRunning = false
    private var pairingActive = false
    private var isTerminating = false
    private var sleepObserver: NSObjectProtocol?
    private var selfTestMode = false
    private var previewCaptureDir: String?
    private var lastAutoConnectUuid: String = ""

    override init() {
        let logDir = FileManager.default.urls(for: .libraryDirectory, in: .userDomainMask).first?
            .appendingPathComponent("Logs/SideSpan", isDirectory: true)
        self.logger = DiagnosticLogger(logDirectory: logDir)
        self.prefs = PreferencesStore()
        self.pairing = PairingStore(logger: logger)
        self.discovery = DiscoveryService(logger: logger)
        super.init()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        let args = CommandLine.arguments
        selfTestMode = args.contains("--self-test")
        if let idx = args.firstIndex(of: "--render-preview"), idx + 1 < args.count {
            previewCaptureDir = args[idx + 1]
        } else if let idx = args.firstIndex(of: "--preview-capture"), idx + 1 < args.count {
            previewCaptureDir = args[idx + 1]
        }

        menuBar = MenuBarController()
        statusWindow = StatusAndPairingWindowController()
        displayWindow = DisplayWindowController(displayEngine: displayEngine)

        coordinator = SessionCoordinator(
            pairing: pairing,
            heartbeat: heartbeat,
            display: displayEngine,
            logger: logger,
            onStartStream: { [weak self] rtspUrl, launch, cfg in
                guard let self = self else { return false }
                return self.startMoonlightStream(rtspUrl: rtspUrl, launch: launch, config: cfg)
            },
            onStopStream: { [weak self] in
                self?.stopMoonlightStream()
            }
        )
        coordinator.autoReconnectEnabled = prefs.preferences.autoConnect
        statusWindow.updatePreferences(codec: prefs.preferences.codecPreset, autoConnect: prefs.preferences.autoConnect)

        wireCallbacks()
        updateUIState(.idle, detail: "等待发现 Windows 主机（_sidespan._udp.local.）")

        if selfTestMode || previewCaptureDir != nil {
            runIsolatedSelfTestAndPreview()
            return
        }

        sleepObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.willSleepNotification, object: nil, queue: .main
        ) { [weak self] _ in
            self?.coordinator.handleSystemWillSleep()
            self?.displayWindow.hideFullscreen()
        }

        discovery.startContinuousBrowse()
        statusWindow.showWindow(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    func applicationWillTerminate(_ notification: Notification) {
        isTerminating = true
        if let o = sleepObserver { NSWorkspace.shared.notificationCenter.removeObserver(o) }
        discovery.stopContinuousBrowse()
        coordinator?.disconnect()
        displayWindow?.hideFullscreen()
    }

    private func wireCallbacks() {
        menuBar.onConnectRequested = { [weak self] in self?.connectBestHost() }
        menuBar.onDisconnectRequested = { [weak self] in
            self?.coordinator.disconnect()
            self?.displayWindow.hideFullscreen()
        }
        menuBar.onOpenStatusWindow = { [weak self] in
            self?.statusWindow.showWindow(nil)
            self?.statusWindow.window?.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
        }
        menuBar.onToggleAutoConnect = { [weak self] enabled in self?.setAutoConnect(enabled) }
        menuBar.onSelectCodec = { [weak self] preset in self?.setCodecPreset(preset) }
        menuBar.onQuitRequested = { NSApp.terminate(nil) }

        displayWindow.onDisconnectRequested = { [weak self] in
            self?.coordinator.disconnect()
            self?.displayWindow.hideFullscreen()
        }
        displayWindow.onRecoverRequested = { [weak self] in
            self?.displayEngine.recoverPipeline(reason: "hotkey-ctrl-opt-shift-r", removeImage: true)
        }

        displayEngine.onStatsUpdated = { [weak self] stats in
            self?.displayWindow.updateStats(stats)
            self?.statusWindow.updateStats(stats)
        }
        displayEngine.onLogMessage = { [weak self] msg in
            self?.logger.info("Moonlight", msg)
        }

        statusWindow.onConnectHost = { [weak self] host in self?.connectOrPair(host: host) }
        statusWindow.onConnectBest = { [weak self] in self?.connectBestHost() }
        statusWindow.onDisconnect = { [weak self] in
            self?.coordinator.disconnect()
            self?.displayWindow.hideFullscreen()
        }
        statusWindow.onCancelPairing = { [weak self] in
            self?.pairingActive = false
            self?.updateUIState(.idle, detail: "已取消本次配对请求。")
        }
        statusWindow.onChangeCodec = { [weak self] preset in self?.setCodecPreset(preset) }
        statusWindow.onToggleAutoConnect = { [weak self] enabled in self?.setAutoConnect(enabled) }
        statusWindow.onConnectManual = { [weak self] addr in
            guard let self = self else { return }
            self.prefs.update { $0.manualHost = addr }
            let manual = DiscoveredHost(
                serviceName: addr, interfaceName: self.detectInterface(for: addr),
                interfaceType: "manual", isWiredEthernet: true,
                ipv4: addr.contains(":") ? nil : addr,
                ipv6LinkLocal: addr.contains(":") ? addr : nil,
                httpPort: 48989, httpsPort: 48984, hbPort: 48995, uuid: "", discoverMs: 0
            )
            self.connectOrPair(host: manual)
        }
        statusWindow.onExportLogs = { [weak self] in self?.exportLogsDialog() }
        statusWindow.onResetPairing = { [weak self] in
            try? self?.pairing.resetPairing()
            self?.statusWindow.clearPairingPin()
            self?.updateUIState(.idle, detail: "已清除本地配对凭据，下次连接需重新输入 4 位 PIN。")
        }

        coordinator.onStateChanged = { [weak self] state, reason in
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.updateUIState(state, detail: reason)
                if state == .streaming {
                    self.statusWindow.clearPairingPin()
                    self.statusWindow.window?.orderOut(nil)
                    self.displayWindow.presentFullscreen()
                } else if state == .idle || state == .sleeping || state == .faulted || state == .reconnecting {
                    self.displayWindow.hideFullscreen()
                    if state != .sleeping && !self.isTerminating {
                        self.statusWindow.showWindow(nil)
                        self.statusWindow.window?.makeKeyAndOrderFront(nil)
                        NSApp.activate(ignoringOtherApps: true)
                    }
                }
            }
        }

        discovery.onHostsUpdated = { [weak self] hosts in
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.discoveredHosts = hosts
                self.statusWindow.updateHosts(hosts)
                if self.prefs.preferences.autoConnect,
                   self.coordinator.state == .idle,
                   let wired = hosts.first(where: { $0.isWiredEthernet }),
                   !wired.uuid.isEmpty,
                   self.pairing.pairedServerCert(forHostUuid: wired.uuid) != nil,
                   self.lastAutoConnectUuid != wired.uuid {
                    self.lastAutoConnectUuid = wired.uuid
                    self.connectOrPair(host: wired)
                }
            }
        }
    }

    private func setAutoConnect(_ enabled: Bool) {
        prefs.update { $0.autoConnect = enabled }
        coordinator.autoReconnectEnabled = enabled
        menuBar.update(state: coordinator.state, autoConnect: enabled, codec: prefs.preferences.codecPreset)
        statusWindow.updatePreferences(codec: prefs.preferences.codecPreset, autoConnect: enabled)
    }

    private func setCodecPreset(_ preset: CodecPreset) {
        prefs.update { $0.codecPreset = preset }
        menuBar.update(state: coordinator.state, autoConnect: prefs.preferences.autoConnect, codec: preset)
        statusWindow.updatePreferences(codec: preset, autoConnect: prefs.preferences.autoConnect)
    }

    private func connectBestHost() {
        if let wired = discoveredHosts.first(where: { $0.isWiredEthernet }) ?? discoveredHosts.first {
            connectOrPair(host: wired)
        } else if !prefs.preferences.manualHost.isEmpty {
            statusWindow.onConnectManual?(prefs.preferences.manualHost)
        } else {
            statusWindow.showWindow(nil)
            updateUIState(.discovering, detail: "暂未发现 Windows 主机，请确认千兆网线已连接且 Windows SideSpan 正在运行。")
        }
    }

    private func connectOrPair(host: DiscoveredHost) {
        guard let addr = host.preferredAddress else {
            updateUIState(.faulted, detail: "主机缺少可用 IPv6/IPv4 地址。")
            return
        }
        let normAddr = ScopeNormalizer.normalizeHostAddress(addr, localInterface: host.interfaceName)
        _ = try? pairing.loadOrCreateIdentity()

        if !host.uuid.isEmpty && pairing.pairedServerCert(forHostUuid: host.uuid) != nil {
            startStreamingSession(host: host, normalizedAddr: normAddr)
            return
        }

        if pairingActive {
            logger.debug("App", "Ignoring duplicate connectOrPair while pairing is already in progress.")
            statusWindow.showWindow(nil)
            return
        }

        pairingActive = true
        let pin = String(format: "%04d", Int.random(in: 0...9999))
        updateUIState(.pairing, detail: "正在向 \(host.serviceName) 发起配对…")
        statusWindow.showWindow(nil)
        statusWindow.showPairingPin(pin, hostLabel: host.serviceName, fingerprint: host.uuid.isEmpty ? "待核验" : host.uuid)

        Task { [weak self] in
            guard let self = self else { return }
            defer { DispatchQueue.main.async { self.pairingActive = false } }
            do {
                let info = try await self.pairing.fetchServerInfo(host: normAddr, httpPort: host.httpPort)
                if !host.uuid.isEmpty, let _ = self.pairing.pairedServerCert(forHostUuid: host.uuid) {
                    DispatchQueue.main.async { self.startStreamingSession(host: host, normalizedAddr: normAddr) }
                    return
                }
                let certPEM = try await self.pairing.pair(host: normAddr, httpPort: host.httpPort, pin: pin, serverInfo: info, sideSpanHostUuid: host.uuid)
                let fp = CryptoIdentityHelper.sha256Hex(of: certPEM).prefix(16)
                DispatchQueue.main.async {
                    self.statusWindow.showPairingPin("完成", hostLabel: host.serviceName, fingerprint: "SHA256:\(fp)…")
                    self.prefs.update { $0.lastPairedHostUuid = host.uuid.isEmpty ? info.uniqueId : host.uuid }
                    let effectiveUuid = host.uuid.isEmpty ? info.uniqueId : host.uuid
                    let updated = DiscoveredHost(
                        serviceName: host.serviceName, interfaceName: host.interfaceName,
                        interfaceType: host.interfaceType, isWiredEthernet: host.isWiredEthernet,
                        ipv4: host.ipv4, ipv6LinkLocal: host.ipv6LinkLocal,
                        httpPort: host.httpPort, httpsPort: info.httpsPort, hbPort: host.hbPort,
                        uuid: effectiveUuid, discoverMs: host.discoverMs
                    )
                    self.startStreamingSession(host: updated, normalizedAddr: normAddr)
                }
            } catch {
                self.logger.error("App", "Pairing failed: \(error.localizedDescription)")
                DispatchQueue.main.async {
                    self.statusWindow.clearPairingPin()
                    self.updateUIState(.faulted, detail: "配对失败：\(error.localizedDescription)")
                }
            }
        }
    }

    private func startStreamingSession(host: DiscoveredHost, normalizedAddr: String) {
        statusWindow.clearPairingPin()
        let cfg = SessionConnectConfig(
            hostAddress: normalizedAddr,
            localInterface: host.interfaceName,
            expectedHostUuid: host.uuid.isEmpty ? nil : host.uuid,
            httpPort: host.httpPort,
            httpsPort: host.httpsPort,
            heartbeatPort: UInt16(host.hbPort),
            mode: "2560x1600x60",
            codec: prefs.preferences.codecPreset
        )
        _ = coordinator.connect(config: cfg)
    }

    private func startMoonlightStream(rtspUrl: String, launch: LaunchResult, config: SessionConnectConfig) -> Bool {
        var serverInfo = SERVER_INFORMATION()
        LiInitializeServerInformation(&serverInfo)

        var streamCfg = STREAM_CONFIGURATION()
        LiInitializeStreamConfiguration(&streamCfg)
        streamCfg.width = 2560
        streamCfg.height = 1600
        streamCfg.fps = 60
        streamCfg.bitrate = 50000
        streamCfg.packetSize = 1392
        streamCfg.streamingRemotely = STREAM_CFG_LOCAL
        streamCfg.audioConfiguration = Int32((0x3 << 16) | (2 << 8) | 0xCA)
        streamCfg.clientRefreshRateX100 = 6000
        streamCfg.colorSpace = COLORSPACE_REC_709
        streamCfg.colorRange = COLOR_RANGE_FULL
        streamCfg.encryptionFlags = ENCFLG_NONE

        let info = coordinator.lastServerInfo
        let appVerStr = (info?.appVersion.isEmpty == false ? info!.appVersion : "7.1.431.-1")
        let gfeVerStr = info?.gfeVersion ?? ""
        let serverScm = Int32(info?.serverCodecModeSupport ?? 0)

        switch config.codec {
        case .h264_420:
            streamCfg.supportedVideoFormats = VIDEO_FORMAT_H264
        case .hevc444:
            if serverScm == 0 || (serverScm & SCM_HEVC_REXT8_444) != 0 {
                streamCfg.supportedVideoFormats = VIDEO_FORMAT_H265_REXT8_444 | VIDEO_FORMAT_H265
            } else {
                logger.info("Stream", "Host SCM (\(serverScm)) does not advertise HEVC RExt 4:4:4; falling back to HEVC 4:2:0")
                streamCfg.supportedVideoFormats = VIDEO_FORMAT_H265
            }
        case .hevc420:
            streamCfg.supportedVideoFormats = VIDEO_FORMAT_H265
        }

        launch.riKey.withUnsafeBytes { raw in
            let src = raw.bindMemory(to: Int8.self).baseAddress!
            withUnsafeMutableBytes(of: &streamCfg.remoteInputAesKey) { dst in
                dst.copyBytes(from: UnsafeRawBufferPointer(start: src, count: min(16, launch.riKey.count)))
            }
        }
        launch.riKeyIv.withUnsafeBytes { raw in
            let src = raw.bindMemory(to: Int8.self).baseAddress!
            withUnsafeMutableBytes(of: &streamCfg.remoteInputAesIv) { dst in
                dst.copyBytes(from: UnsafeRawBufferPointer(start: src, count: min(16, launch.riKeyIv.count)))
            }
        }

        var videoCallbacks = displayEngine.makeVideoCallbacks()
        var connCallbacks = displayEngine.makeConnectionCallbacks()

        logger.info("Stream", "Starting LiStartConnection host=\(config.hostAddress) rtsp=\(rtspUrl) appVer=\(appVerStr) scm=\(serverScm) codec=\(config.codec.rawValue)")
        let rc = config.hostAddress.withCString { addrC in
            rtspUrl.withCString { rtspC in
                appVerStr.withCString { verC in
                    gfeVerStr.withCString { gfeC in
                        serverInfo.address = addrC
                        serverInfo.rtspSessionUrl = rtspC
                        serverInfo.serverInfoAppVersion = verC
                        serverInfo.serverInfoGfeVersion = gfeC
                        serverInfo.serverCodecModeSupport = serverScm
                        return LiStartConnection(&serverInfo, &streamCfg, &connCallbacks, &videoCallbacks, nil, nil, 0, nil, 0)
                    }
                }
            }
        }

        streamRunning = (rc == 0)
        logger.info("Stream", "LiStartConnection rc=\(rc) codec=\(config.codec.rawValue)")
        return streamRunning
    }

    private func stopMoonlightStream() {
        guard streamRunning else { return }
        streamRunning = false
        LiStopConnection()
        logger.info("Stream", "LiStopConnection completed")
    }

    private func updateUIState(_ state: ClientState, detail: String) {
        menuBar.update(state: state, autoConnect: prefs.preferences.autoConnect, codec: prefs.preferences.codecPreset)
        statusWindow.updateStatus(state: state, detail: detail)
    }

    private func detectInterface(for addr: String) -> String {
        if let pct = addr.firstIndex(of: "%") {
            return String(addr[addr.index(after: pct)...])
        }
        return "en7"
    }

    private func exportLogsDialog() {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = "sidespan-mac-diagnostics.log"
        if panel.runModal() == .OK, let url = panel.url {
            try? logger.exportRedactedText().write(to: url, atomically: true, encoding: .utf8)
        }
    }

    private func captureWindow(_ win: NSWindow, to url: URL, appearance: NSAppearance.Name) {
        let targetApp = NSAppearance(named: appearance) ?? NSAppearance(named: .darkAqua)!
        NSApp.appearance = targetApp
        NSApp.activate(ignoringOtherApps: true)
        win.makeKeyAndOrderFront(nil)
        win.displayIfNeeded()
        win.contentView?.layoutSubtreeIfNeeded()
        RunLoop.current.run(until: Date().addingTimeInterval(0.45))

        if CGPreflightScreenCaptureAccess(), win.windowNumber > 0 {
            let proc = Process()
            proc.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
            proc.arguments = ["-x", "-o", "-l", "\(win.windowNumber)", url.path]
            try? proc.run()
            proc.waitUntilExit()
            if proc.terminationStatus == 0,
               let size = (try? FileManager.default.attributesOfItem(atPath: url.path)[.size] as? Int),
               size > 0 {
                return
            }
        }

        if let view = win.contentView {
            let bounds = view.bounds
            targetApp.performAsCurrentDrawingAppearance {
                if let rep = view.bitmapImageRepForCachingDisplay(in: bounds) {
                    view.cacheDisplay(in: bounds, to: rep)
                    if let png = rep.representation(using: .png, properties: [:]) {
                        try? png.write(to: url)
                    }
                }
            }
        }
    }

    private func runIsolatedSelfTestAndPreview() {
        // Verify pure system-adaptive invariant: window.appearance MUST be nil!
        guard statusWindow.window?.appearance == nil else {
            fputs("FAIL: window.appearance must remain nil for system-adaptive macOS 13–26 rendering!\n", stderr)
            exit(2)
        }

        statusWindow.applyPreviewData()
        menuBar.update(state: .discovering, autoConnect: true, codec: .hevc444)

        if let dir = previewCaptureDir {
            let dirURL = URL(fileURLWithPath: dir)
            try? FileManager.default.createDirectory(at: dirURL, withIntermediateDirectories: true)
            let modeArg = CommandLine.arguments.firstIndex(of: "--preview-mode").flatMap { idx in
                idx + 1 < CommandLine.arguments.count ? CommandLine.arguments[idx + 1] : nil
            } ?? "all"

            NSApp.setActivationPolicy(.regular)

            if modeArg == "all" || modeArg == "light" {
                NSApp.appearance = (modeArg == "light") ? nil : NSAppearance(named: .aqua)
                let lightCtrl = StatusAndPairingWindowController()
                lightCtrl.applyPreviewData()
                lightCtrl.model.selectedTab = .connect
                if let lw = lightCtrl.window {
                    captureWindow(lw, to: dirURL.appendingPathComponent("mac-native-connect-light.png"), appearance: .aqua)
                    lw.orderOut(nil)
                }
            }

            if modeArg == "all" || modeArg == "dark" {
                NSApp.appearance = (modeArg == "dark") ? nil : NSAppearance(named: .darkAqua)
                let darkCtrl = StatusAndPairingWindowController()
                darkCtrl.applyPreviewData()
                if let dw = darkCtrl.window {
                    darkCtrl.model.selectedTab = .connect
                    captureWindow(dw, to: dirURL.appendingPathComponent("mac-native-connect-dark.png"), appearance: .darkAqua)

                    darkCtrl.model.selectedTab = .display
                    captureWindow(dw, to: dirURL.appendingPathComponent("mac-native-display.png"), appearance: .darkAqua)

                    darkCtrl.model.selectedTab = .diagnostics
                    captureWindow(dw, to: dirURL.appendingPathComponent("mac-native-diagnostics.png"), appearance: .darkAqua)

                    // Render PairingSheetView standalone with semantic system windowBackgroundColor
                    darkCtrl.showPairingPin("4829", hostLabel: "Y7000P", fingerprint: "SHA256:example-pinned-preview-only")
                    let sheetRoot = PairingSheetView(model: darkCtrl.model)
                        .background(Color(nsColor: .windowBackgroundColor))
                    let sheetWin = NSWindow(
                        contentRect: NSRect(x: 0, y: 0, width: 440, height: 320),
                        styleMask: [.titled], backing: .buffered, defer: false
                    )
                    sheetWin.appearance = nil
                    sheetWin.backgroundColor = .windowBackgroundColor
                    let sheetHost = NSHostingController(rootView: sheetRoot)
                    if #available(macOS 13.0, *) { sheetHost.sizingOptions = [] }
                    sheetWin.contentViewController = sheetHost
                    sheetWin.setContentSize(NSSize(width: 440, height: 320))
                    captureWindow(sheetWin, to: dirURL.appendingPathComponent("mac-native-pairing-sheet.png"), appearance: .darkAqua)
                    sheetWin.orderOut(nil)
                    dw.orderOut(nil)
                }
            }

            NSApp.appearance = nil
        }

        print("[SelfTest] SideSpan.app v\(SideSpanVersion.current()) OK (pure SwiftUI NavigationSplitView, appearance=nil, MenuBar template icon, HUD NSVisualEffectView)")
        NSApp.terminate(nil)
        exit(0)
    }
}

setbuf(stdout, nil)
setbuf(stderr, nil)

let app = NSApplication.shared
app.setActivationPolicy(.accessory) // LSUIElement menu bar app
let delegate = SideSpanAppDelegate()
app.delegate = delegate
app.run()
