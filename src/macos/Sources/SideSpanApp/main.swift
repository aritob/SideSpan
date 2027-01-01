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
    private var autoPolicy = AutoConnectPolicy()
    private var absenceCheck: DispatchWorkItem?
    private var wakeCheck: DispatchWorkItem?
    private var resumeCheck: DispatchWorkItem?
    private var currentUuid = ""
    private var pairingTask: Task<Void, Never>?
    private var pairingGeneration: UInt64 = 0
    private var wakeObserver: NSObjectProtocol?

    private func cancelPairing() {
        pairingGeneration &+= 1
        pairingTask?.cancel()
        pairingTask = nil
        pairingActive = false
        statusWindow.clearPairingPin()
    }

    private func userDisconnect() {
        cancelPairing()
        if !currentUuid.isEmpty { autoPolicy.suppress(currentUuid) }
        coordinator.disconnect()
    }

    private func refreshAutoConnect() {
        absenceCheck?.cancel()
        guard !autoPolicy.isSystemSleepingOrWaking else { return }
        if let delay = autoPolicy.updateHosts(Set(discoveredHosts.map(\.uuid)), now: ProcessInfo.processInfo.systemUptime) {
            let check = DispatchWorkItem { [weak self] in self?.refreshAutoConnect() }
            absenceCheck = check
            DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: check)
        }
        evaluateAutoConnect()
    }

    private func evaluateAutoConnect() {
        guard !autoPolicy.isSystemSleepingOrWaking else { return }
        guard prefs.preferences.autoConnect, !pairingActive, coordinator.state == .idle,
              let host = discoveredHosts.first(where: {
                  $0.isWiredEthernet && !$0.uuid.isEmpty && autoPolicy.allows($0.uuid) &&
                  pairing.pairedServerCert(forHostUuid: $0.uuid) != nil
              }) else { return }
        connectOrPair(host: host)
    }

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

        buildMainMenu()

        menuBar = MenuBarController()
        statusWindow = StatusAndPairingWindowController()
        displayWindow = DisplayWindowController(displayEngine: displayEngine)
        displayWindow.preventSleepEnabled = prefs.preferences.preventSleepWhileStreaming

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
        statusWindow.updatePreferences(prefs: prefs.preferences)

        wireCallbacks()
        updateUIState(.idle, detail: "有线网口自动发现中")

        if selfTestMode || previewCaptureDir != nil {
            runIsolatedSelfTestAndPreview()
            return
        }

        sleepObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.willSleepNotification, object: nil, queue: .main
        ) { [weak self] _ in
            guard let self = self else { return }
            self.wakeCheck?.cancel()
            self.resumeCheck?.cancel()
            self.absenceCheck?.cancel()
            self.autoPolicy.willSleep()
            self.discovery.stopContinuousBrowse()
            self.discoveredHosts = []
            self.cancelPairing()
            let active = self.coordinator.handleSystemWillSleep()
            self.logger.info("AutoConnect", "Sleep active=\(active) generation=\(self.autoPolicy.generation)")
            guard active else { return }
            self.displayWindow.hideDisplay()
        }

        wakeObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didWakeNotification, object: nil, queue: .main
        ) { [weak self] _ in
            guard let self = self else { return }
            guard let generation = self.autoPolicy.didWake() else { return }
            self.logger.info("AutoConnect", "Wake generation=\(generation) state=\(self.coordinator.state)")
            self.discovery.startContinuousBrowse()
            self.wakeCheck?.cancel()
            let check = DispatchWorkItem { [weak self] in
                guard let self = self, self.autoPolicy.finishWake(generation) else { return }
                self.logger.info("AutoConnect", "Wake stable state=\(self.coordinator.state) suppressed=\(self.autoPolicy.suppressedAutoConnectUuids.count)")
                self.refreshAutoConnect()
            }
            self.wakeCheck = check
            DispatchQueue.main.asyncAfter(deadline: .now() + 8, execute: check)
            guard self.autoPolicy.canResume(generation, state: self.coordinator.state) else { return }
            let resume = DispatchWorkItem { [weak self] in
                guard let self = self, self.autoPolicy.canResume(generation, state: self.coordinator.state) else { return }
                self.coordinator.resumeAfterWake(restore: self.prefs.preferences.autoConnect)
            }
            self.resumeCheck = resume
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.5, execute: resume)
        }
        _ = try? pairing.loadIdentity()
        discovery.startContinuousBrowse()
        statusWindow.showWindow(nil)
        statusWindow.window?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if coordinator?.state == .streaming {
            displayWindow?.window?.makeKeyAndOrderFront(nil)
        } else {
            statusWindow?.showWindow(nil)
            statusWindow?.window?.makeKeyAndOrderFront(nil)
        }
        NSApp.activate(ignoringOtherApps: true)
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        isTerminating = true
        if let o = sleepObserver { NSWorkspace.shared.notificationCenter.removeObserver(o) }
        cancelPairing()
        if let o = wakeObserver { NSWorkspace.shared.notificationCenter.removeObserver(o) }
        discovery.stopContinuousBrowse()
        coordinator?.disconnect()
        displayWindow?.hideDisplay()
    }

    private func buildMainMenu() {
        let mainMenu = NSMenu()

        // SideSpan App Menu
        let appMenuItem = NSMenuItem()
        let appMenu = NSMenu()
        appMenu.addItem(NSMenuItem(title: "关于 SideSpan", action: #selector(openAboutTab), keyEquivalent: ""))
        appMenu.addItem(NSMenuItem.separator())
        appMenu.addItem(NSMenuItem(title: "隐藏 SideSpan", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h"))
        let hideOthers = NSMenuItem(title: "隐藏其他", action: #selector(NSApplication.hideOtherApplications(_:)), keyEquivalent: "h")
        hideOthers.keyEquivalentModifierMask = [.command, .option]
        appMenu.addItem(hideOthers)
        appMenu.addItem(NSMenuItem(title: "显示全部", action: #selector(NSApplication.unhideAllApplications(_:)), keyEquivalent: ""))
        appMenu.addItem(NSMenuItem.separator())
        appMenu.addItem(NSMenuItem(title: "退出 SideSpan", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q"))
        appMenuItem.submenu = appMenu
        mainMenu.addItem(appMenuItem)

        // Edit Menu (enables Cmd+C/V/A/Z in manual IP text field)
        let editMenuItem = NSMenuItem()
        let editMenu = NSMenu(title: "编辑")
        editMenu.addItem(NSMenuItem(title: "撤销", action: Selector(("undo:")), keyEquivalent: "z"))
        editMenu.addItem(NSMenuItem(title: "重做", action: Selector(("redo:")), keyEquivalent: "Z"))
        editMenu.addItem(NSMenuItem.separator())
        editMenu.addItem(NSMenuItem(title: "剪切", action: #selector(NSText.cut(_:)), keyEquivalent: "x"))
        editMenu.addItem(NSMenuItem(title: "复制", action: #selector(NSText.copy(_:)), keyEquivalent: "c"))
        editMenu.addItem(NSMenuItem(title: "粘贴", action: #selector(NSText.paste(_:)), keyEquivalent: "v"))
        editMenu.addItem(NSMenuItem(title: "全选", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a"))
        editMenuItem.submenu = editMenu
        mainMenu.addItem(editMenuItem)

        // Window Menu
        let windowMenuItem = NSMenuItem()
        let windowMenu = NSMenu(title: "窗口")
        windowMenu.addItem(NSMenuItem(title: "关闭", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w"))
        windowMenu.addItem(NSMenuItem(title: "最小化", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m"))
        windowMenuItem.submenu = windowMenu
        mainMenu.addItem(windowMenuItem)

        NSApp.mainMenu = mainMenu
        NSApp.windowsMenu = windowMenu
    }

    @objc private func openAboutTab() {
        statusWindow?.model.selectedTab = .about
        statusWindow?.showWindow(nil)
        statusWindow?.window?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    private func profileSummary() -> String {
        let p = prefs.preferences
        let sz = currentTargetResolution()
        return "\(sz.width)×\(sz.height) · \(p.frameRatePreset.rawValue) FPS · \(p.bitratePreset.mbps) Mbps"
    }

    private func currentTargetResolution() -> (width: Int, height: Int) {
        let mainScreen = NSScreen.main ?? NSScreen.screens.first
        let scale = mainScreen?.backingScaleFactor ?? 2.0
        let px: (width: Int, height: Int)? = mainScreen.map { s in
            if let id = s.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? UInt32,
               let mode = CGDisplayCopyDisplayMode(id) {
                // Scaled Retina modes report the compositor's oversampled buffer.
                if mode.ioFlags & UInt32(kDisplayModeNativeFlag) == 0,
                   let modes = CGDisplayCopyAllDisplayModes(id, [kCGDisplayShowDuplicateLowResolutionModes: true] as CFDictionary) as? [CGDisplayMode],
                   let native = modes.first(where: { $0.ioFlags & UInt32(kDisplayModeNativeFlag) != 0 }) {
                    return (native.pixelWidth, native.pixelHeight)
                }
                return (mode.pixelWidth, mode.pixelHeight)
            }
            return (width: Int((s.frame.width * scale).rounded()), height: Int((s.frame.height * scale).rounded()))
        }
        return prefs.preferences.resolutionPreset.resolveSize(screenPixels: px)
    }

    private func wireCallbacks() {
        menuBar.onConnectRequested = { [weak self] in self?.connectBestHost() }
        menuBar.onDisconnectRequested = { [weak self] in
            self?.userDisconnect()
            self?.displayWindow.hideDisplay()
        }
        menuBar.onOpenStatusWindow = { [weak self] in
            self?.statusWindow.showWindow(nil)
            self?.statusWindow.window?.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
        }
        menuBar.onToggleAutoConnect = { [weak self] enabled in self?.setAutoConnect(enabled) }
        menuBar.onSelectDisplayMode = { [weak self] mode in self?.setDisplayMode(mode) }
        menuBar.onSelectCodec = { [weak self] preset in self?.setCodecPreset(preset) }
        menuBar.onQuitRequested = { NSApp.terminate(nil) }

        displayWindow.onDisconnectRequested = { [weak self] in
            self?.userDisconnect()
            self?.displayWindow.hideDisplay()
        }
        displayWindow.onRecoverRequested = { [weak self] in
            self?.displayEngine.recoverPipeline(reason: "hotkey-ctrl-opt-shift-r", removeImage: true)
        }
        displayWindow.onDisplayModeToggled = { [weak self] mode in
            guard let self = self else { return }
            self.prefs.update { $0.displayModePreset = mode }
            self.statusWindow.updatePreferences(prefs: self.prefs.preferences)
            self.refreshMenuBar()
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
            self?.userDisconnect()
            self?.displayWindow.hideDisplay()
        }
        statusWindow.onCancelPairing = { [weak self] in
            self?.cancelPairing()
            self?.updateUIState(.idle, detail: "已取消本次配对请求")
        }
        statusWindow.onChangeResolution = { [weak self] preset in
            self?.prefs.update { $0.resolutionPreset = preset }
            self?.refreshMenuBar()
        }
        statusWindow.onChangeFrameRate = { [weak self] preset in
            self?.prefs.update { $0.frameRatePreset = preset }
            self?.refreshMenuBar()
        }
        statusWindow.onChangeBitrate = { [weak self] preset in
            self?.prefs.update { $0.bitratePreset = preset }
            self?.refreshMenuBar()
        }
        statusWindow.onChangeCodec = { [weak self] preset in self?.setCodecPreset(preset) }
        statusWindow.onChangeDisplayMode = { [weak self] mode in self?.setDisplayMode(mode) }
        statusWindow.onTogglePreventSleep = { [weak self] enabled in
            guard let self = self else { return }
            self.prefs.update { $0.preventSleepWhileStreaming = enabled }
            self.displayWindow.setPreventSleepEnabled(enabled)
        }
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
        statusWindow.onCopyDiagnostics = { [weak self] in self?.copyDiagnosticsToClipboard() }
        statusWindow.onExportLogs = { [weak self] in self?.exportLogsDialog() }
        statusWindow.onResetPairing = { [weak self] in
            self?.cancelPairing()
            do { try self?.pairing.resetPairing() }
            catch {
                self?.updateUIState(.faulted, detail: "清除配对失败：\(error.localizedDescription)")
                return
            }
            self?.statusWindow.clearPairingPin()
            self?.updateUIState(.idle, detail: "已清除本地配对凭据")
        }
        statusWindow.onCheckUpdate = { [weak self] in self?.checkForUpdates() }
        statusWindow.onOpenReleaseUrl = { urlStr in
            guard UpdateChecker.isAllowedReleaseUrl(urlStr), let url = URL(string: urlStr) else { return }
            NSWorkspace.shared.open(url)
        }
        statusWindow.onQuitRequested = { NSApp.terminate(nil) }

        coordinator.onStateChanged = { [weak self] state, reason in
            DispatchQueue.main.async {
                guard let self = self else { return }
                if reason == "vdd_lost:manual_restore" || reason == "vdd_lost:host_stopping" {
                    self.autoPolicy.suppress(self.currentUuid)
                }
                let neg = self.coordinator.lastNegotiatedConfig
                let modeLabel = neg.map { "\($0.width)×\($0.height) @ \($0.fps)Hz" } ?? ""
                let detail = self.friendlyDetail(state: state, reason: reason, neg: neg)
                self.updateUIState(state, detail: detail, modeLabel: modeLabel)

                if state == .streaming {
                    self.statusWindow.clearPairingPin()
                    self.statusWindow.window?.orderOut(nil)
                    let effW = neg?.width ?? self.currentTargetResolution().width
                    let effH = neg?.height ?? self.currentTargetResolution().height
                    self.displayWindow.present(mode: self.prefs.preferences.displayModePreset, width: effW, height: effH)
                } else if state == .idle || state == .sleeping || state == .faulted || state == .reconnecting {
                    self.displayWindow.hideDisplay()
                    if state != .sleeping && reason != "wake" && !self.isTerminating {
                        self.statusWindow.showWindow(nil)
                        self.statusWindow.window?.makeKeyAndOrderFront(nil)
                        NSApp.activate(ignoringOtherApps: true)
                    }
                }
            }
        }

        discovery.onHostsUpdated = { [weak self] hosts in
            guard let self = self else { return }
            self.discoveredHosts = hosts
            self.autoPolicy.observed(Set(hosts.map(\.uuid)))
            self.logger.info("AutoConnect", "Wired hosts=\(hosts.count) suppressed=\(self.autoPolicy.suppressedAutoConnectUuids.count)")
            self.statusWindow.updateHosts(hosts)
            if self.coordinator.state == .idle, let first = hosts.first {
                self.updateUIState(.idle, detail: "有线 \(first.interfaceName) · 已发现 \(first.serviceName)")
            }
            self.refreshAutoConnect()
        }
    }

    private func friendlyDetail(state: ClientState, reason: String, neg: SessionConnectConfig?) -> String {
        if reason.hasPrefix("stream_started_fallback:") {
            let eff = reason.replacingOccurrences(of: "stream_started_fallback:", with: "")
            return "已安全回退至 \(eff)"
        }
        if state == .streaming, let n = neg {
            return "\(n.bitrateKbps / 1000) Mbps · \(self.prefs.preferences.displayModePreset == .windowed ? "窗口模式" : "无边框全屏")"
        }
        if state == .idle, let first = discoveredHosts.first {
            return "有线 \(first.interfaceName) · 已发现 \(first.serviceName)"
        }
        return reason
    }

    private func refreshMenuBar() {
        menuBar.update(
            state: coordinator.state,
            autoConnect: prefs.preferences.autoConnect,
            codec: prefs.preferences.codecPreset,
            displayMode: prefs.preferences.displayModePreset,
            profileSummary: profileSummary()
        )
    }

    private func setAutoConnect(_ enabled: Bool) {
        prefs.update { $0.autoConnect = enabled }
        coordinator.autoReconnectEnabled = enabled
        if enabled {
            autoPolicy.resetSuppression()
            evaluateAutoConnect()
        }
        statusWindow.updatePreferences(prefs: prefs.preferences)
        refreshMenuBar()
    }

    private func setDisplayMode(_ mode: DisplayModePreset) {
        prefs.update { $0.displayModePreset = mode }
        displayWindow.switchDisplayMode(mode)
        statusWindow.updatePreferences(prefs: prefs.preferences)
        refreshMenuBar()
    }

    private func setCodecPreset(_ preset: CodecPreset) {
        prefs.update { $0.codecPreset = preset }
        statusWindow.updatePreferences(prefs: prefs.preferences)
        refreshMenuBar()
    }

    private func copyDiagnosticsToClipboard() {
        let m = statusWindow.model
        var lines = [
            "SideSpan macOS v\(SideSpanVersion.current())",
            "状态：\(m.statusTitle) (\(m.statusDetail))",
            "参数预设：\(profileSummary()) · \(prefs.preferences.codecPreset.displayName)",
            "网络详情：\(m.networkSummaryDetail)"
        ]
        if let s = m.lastStats {
            lines.append(String(format: "实时指标：%@ %dx%d @ %.1f FPS | RTT %u ms | enq %.2f ms | drop %d",
                                s.codecName, s.width, s.height, s.fps, s.rttMs, s.enqueueMs, s.droppedFrames))
        }
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.setString(lines.joined(separator: "\n"), forType: .string)
        m.copyFeedbackText = "已复制"
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.5) {
            if self.statusWindow.model.copyFeedbackText == "已复制" {
                self.statusWindow.model.copyFeedbackText = nil
            }
        }
    }

    private func checkForUpdates() {
        let model = statusWindow.model
        guard !model.isCheckingUpdate else { return }
        model.isCheckingUpdate = true
        model.updateMessage = nil
        model.updateReleaseUrl = nil

        Task {
            let res = await UpdateChecker.checkLatest(currentVersion: SideSpanVersion.current())
            DispatchQueue.main.async {
                model.isCheckingUpdate = false
                model.updateMessage = res.message
                model.updateReleaseUrl = res.releaseUrl
                if res.status == .updateAvailable {
                    model.isUpdateAlertPresented = true
                }
            }
        }
    }

    private func connectBestHost() {
        if let wired = discoveredHosts.first(where: { $0.isWiredEthernet }) ?? discoveredHosts.first {
            connectOrPair(host: wired)
        } else if !prefs.preferences.manualHost.isEmpty {
            statusWindow.onConnectManual?(prefs.preferences.manualHost)
        } else {
            statusWindow.showWindow(nil)
            updateUIState(.discovering, detail: "暂未发现 Windows 主机")
        }
    }

    private func connectOrPair(host: DiscoveredHost) {
        guard let addr = host.preferredAddress else {
            updateUIState(.faulted, detail: "主机缺少可用 IPv6/IPv4 地址")
            return
        }
        let normAddr = ScopeNormalizer.normalizeHostAddress(addr, localInterface: host.interfaceName)
        cancelPairing()
        if coordinator.state != .idle { coordinator.disconnect() }
        autoPolicy.release(host.uuid)
        currentUuid = host.uuid
        let gen = pairingGeneration
        if host.uuid.isEmpty {
            pairingActive = true
            updateUIState(.pairing, detail: "正在探测主机身份")
            pairingTask = Task { @MainActor [weak self] in
                guard let self = self else { return }
                let ack = await self.heartbeat.probeHostUuid(host: normAddr, port: UInt16(host.hbPort))
                guard !Task.isCancelled, gen == self.pairingGeneration else { return }
                self.pairingActive = false
                guard let ack = ack else {
                    self.updateUIState(.faulted, detail: "心跳探测超时，无法确认主机身份")
                    return
                }
                self.connectOrPair(host: DiscoveredHost(
                    serviceName: host.serviceName, interfaceName: host.interfaceName,
                    interfaceType: host.interfaceType, isWiredEthernet: host.isWiredEthernet,
                    ipv4: host.ipv4, ipv6LinkLocal: host.ipv6LinkLocal,
                    httpPort: ack.sunshinePort, httpsPort: ack.httpsPort, hbPort: host.hbPort,
                    uuid: ack.hostUuid, discoverMs: host.discoverMs))
            }
            return
        }
        _ = try? pairing.loadOrCreateIdentity()

        if !host.uuid.isEmpty && pairing.pairedServerCert(forHostUuid: host.uuid) != nil {
            startStreamingSession(host: host, normalizedAddr: normAddr)
            return
        }

        pairingActive = true
        let pin = String(format: "%04d", Int.random(in: 0...9999))
        updateUIState(.pairing, detail: "正在向 \(host.serviceName) 发起配对")
        statusWindow.showWindow(nil)
        statusWindow.showPairingPin(pin, hostLabel: host.serviceName, fingerprint: host.uuid.isEmpty ? "待核验" : host.uuid)

        pairingTask = Task { @MainActor [weak self] in
            guard let self = self else { return }
            defer { if gen == self.pairingGeneration { self.pairingActive = false } }
            do {
                let info = try await self.pairing.fetchServerInfo(host: normAddr, httpPort: host.httpPort)
                guard !Task.isCancelled, gen == self.pairingGeneration else { return }
                _ = try await self.pairing.pair(host: normAddr, httpPort: host.httpPort, pin: pin,
                                               serverInfo: info, sideSpanHostUuid: host.uuid)
                guard !Task.isCancelled, gen == self.pairingGeneration else { return }
                self.prefs.update { $0.lastPairedHostUuid = host.uuid }
                self.statusWindow.clearPairingPin()
                self.startStreamingSession(host: host, normalizedAddr: normAddr)
            } catch {
                guard !Task.isCancelled, gen == self.pairingGeneration else { return }
                self.statusWindow.clearPairingPin()
                self.updateUIState(.faulted, detail: "配对失败：\(error.localizedDescription)")
            }
        }
    }

    private func startStreamingSession(host: DiscoveredHost, normalizedAddr: String) {
        statusWindow.clearPairingPin()
        let sz = currentTargetResolution()
        let fps = prefs.preferences.frameRatePreset.rawValue
        let bitrate = prefs.preferences.bitratePreset.rawValue
        let cfg = SessionConnectConfig(
            hostAddress: normalizedAddr,
            localInterface: host.interfaceName,
            expectedHostUuid: host.uuid.isEmpty ? nil : host.uuid,
            httpPort: host.httpPort,
            httpsPort: host.httpsPort,
            heartbeatPort: UInt16(host.hbPort),
            mode: "\(sz.width)x\(sz.height)x\(fps)",
            codec: prefs.preferences.codecPreset,
            width: sz.width,
            height: sz.height,
            fps: fps,
            bitrateKbps: bitrate
        )
        _ = coordinator.connect(config: cfg)
    }

    private func startMoonlightStream(rtspUrl: String, launch: LaunchResult, config: SessionConnectConfig) -> Bool {
        var serverInfo = SERVER_INFORMATION()
        LiInitializeServerInformation(&serverInfo)

        var streamCfg = STREAM_CONFIGURATION()
        LiInitializeStreamConfiguration(&streamCfg)
        streamCfg.width = Int32(config.width)
        streamCfg.height = Int32(config.height)
        streamCfg.fps = Int32(config.fps)
        streamCfg.bitrate = Int32(config.bitrateKbps)
        streamCfg.packetSize = 1392
        streamCfg.streamingRemotely = STREAM_CFG_LOCAL
        streamCfg.audioConfiguration = Int32((0x3 << 16) | (2 << 8) | 0xCA)
        streamCfg.clientRefreshRateX100 = Int32(config.fps * 100)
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

        logger.info("Stream", "Starting LiStartConnection host=\(config.hostAddress) mode=\(config.width)x\(config.height)@\(config.fps) bitrate=\(config.bitrateKbps)kbps codec=\(config.codec.rawValue)")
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
        logger.info("Stream", "LiStartConnection rc=\(rc) mode=\(config.width)x\(config.height)@\(config.fps) codec=\(config.codec.rawValue)")
        return streamRunning
    }

    private func stopMoonlightStream() {
        guard streamRunning else { return }
        streamRunning = false
        LiStopConnection()
        logger.info("Stream", "LiStopConnection completed")
    }

    private func updateUIState(_ state: ClientState, detail: String, modeLabel: String = "") {
        statusWindow.updateStatus(state: state, detail: detail, modeLabel: modeLabel)
        refreshMenuBar()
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
        guard statusWindow.window?.appearance == nil else {
            fputs("FAIL: window.appearance must remain nil for system-adaptive macOS 13–26 rendering!\n", stderr)
            exit(2)
        }
        guard SideSpanNavTab.allCases.map(\.title) == ["连接", "显示", "通用", "维护与诊断", "关于"] else {
            fputs("FAIL: macOS navigation tabs must match exact 5-tab layout!\n", stderr)
            exit(3)
        }

        // Verify SleepPreventionGuard acquire/release cycle is idempotent and cleanly releases
        let resolution = currentTargetResolution()
        print("SideSpan target: \(resolution.width)x\(resolution.height)")
        let guardTest = SleepPreventionGuard()
        guardTest.acquire(reason: "SideSpan self-test")
        guard guardTest.isActive else {
            fputs("FAIL: SleepPreventionGuard failed to acquire!\n", stderr)
            exit(4)
        }
        guardTest.release()
        guard !guardTest.isActive else {
            fputs("FAIL: SleepPreventionGuard failed to release!\n", stderr)
            exit(5)
        }

        statusWindow.applyPreviewData()
        refreshMenuBar()

        if let dir = previewCaptureDir {
            let dirURL = URL(fileURLWithPath: dir)
            try? FileManager.default.createDirectory(at: dirURL, withIntermediateDirectories: true)

            NSApp.appearance = NSAppearance(named: .darkAqua)
            let darkCtrl = StatusAndPairingWindowController()
            darkCtrl.applyPreviewData()
            if let dw = darkCtrl.window {
                for (tab, filename) in [
                    (SideSpanNavTab.connect, "mac-v11-connect-dark.png"),
                    (SideSpanNavTab.display, "mac-v11-display-dark.png"),
                    (SideSpanNavTab.general, "mac-v11-general-dark.png"),
                    (SideSpanNavTab.maintenance, "mac-v11-maintenance-dark.png"),
                    (SideSpanNavTab.about, "mac-v11-about-dark.png")
                ] {
                    darkCtrl.model.selectedTab = tab
                    captureWindow(dw, to: dirURL.appendingPathComponent(filename), appearance: .darkAqua)
                }
                dw.orderOut(nil)
            }
            NSApp.appearance = nil
        }

        print("[SelfTest] SideSpan.app v\(SideSpanVersion.current()) OK (5 tabs, appearance=nil, Dock regular app, SleepPreventionGuard acquire/release, windowed mode)")
        NSApp.terminate(nil)
        exit(0)
    }
}

setbuf(stdout, nil)
setbuf(stderr, nil)

let app = NSApplication.shared
// Regular app so icon appears in Dock & Cmd+Tab while keeping MenuBar status item.
app.setActivationPolicy(.regular)
let delegate = SideSpanAppDelegate()
app.delegate = delegate
app.run()
