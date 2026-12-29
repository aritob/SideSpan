import Foundation

public struct SessionConnectConfig: Sendable {
    public let hostAddress: String
    public let localInterface: String
    public let expectedHostUuid: String?
    public let httpPort: Int
    public let httpsPort: Int
    public let heartbeatPort: UInt16
    public let appId: String
    public let mode: String
    public let codec: CodecPreset
    public let width: Int
    public let height: Int
    public let fps: Int
    public let bitrateKbps: Int

    public init(hostAddress: String,
                localInterface: String,
                expectedHostUuid: String?,
                httpPort: Int = 48989,
                httpsPort: Int = 48984,
                heartbeatPort: UInt16 = 48995,
                appId: String = "1",
                mode: String = "2560x1600x60",
                codec: CodecPreset = .hevc444,
                width: Int? = nil,
                height: Int? = nil,
                fps: Int? = nil,
                bitrateKbps: Int = 50000) {
        self.hostAddress = hostAddress
        self.localInterface = localInterface
        self.expectedHostUuid = expectedHostUuid?.uppercased()
        self.httpPort = httpPort
        self.httpsPort = httpsPort
        self.heartbeatPort = heartbeatPort
        self.appId = appId
        let parsed = Self.parseMode(mode)
        self.width = width ?? parsed.width
        self.height = height ?? parsed.height
        self.fps = fps ?? parsed.fps
        self.mode = "\(self.width)x\(self.height)x\(self.fps)"
        self.codec = codec
        self.bitrateKbps = bitrateKbps
    }

    private static func parseMode(_ mode: String) -> (width: Int, height: Int, fps: Int) {
        let parts = mode.lowercased().split(separator: "x").compactMap { Int($0) }
        if parts.count == 3, parts[0] >= 640, parts[1] >= 480, parts[2] >= 24 {
            return (parts[0], parts[1], parts[2])
        }
        return (2560, 1600, 60)
    }
}

/// Core macOS session coordinator enforcing the P0 anti-race invariant:
/// NEVER calls `/launch` or starts video streaming until Windows confirms
/// `ack(vddActive: true, streamReady: true)`.
/// Also normalizes Windows `%21` zone IDs in `rtspSessionUrl` to local `%<iface>`,
/// checks host UUID consistency, and clears the display immediately on `vdd_lost`, timeout, or sleep.
public final class SessionCoordinator: @unchecked Sendable {
    private let pairing: PairingClientProtocol
    private let heartbeat: HeartbeatTransportProtocol
    private let display: VideoDisplayProtocol
    private let logger: DiagnosticLogger?
    private let onStartStream: ((String, LaunchResult, SessionConnectConfig) -> Bool)
    private let onStopStream: (() -> Void)
    private let lock = NSLock()

    private var activeConfig: SessionConnectConfig?
    private var launchInFlight = false
    private var streamStarted = false
    private var currentState: ClientState = .idle
    public private(set) var lastServerInfo: ServerInfo?
    public private(set) var lastNegotiatedConfig: SessionConnectConfig?
    public var autoReconnectEnabled: Bool = true

    public var onStateChanged: ((ClientState, String) -> Void)?

    public init(pairing: PairingClientProtocol,
                heartbeat: HeartbeatTransportProtocol,
                display: VideoDisplayProtocol,
                logger: DiagnosticLogger? = nil,
                onStartStream: @escaping (String, LaunchResult, SessionConnectConfig) -> Bool,
                onStopStream: @escaping () -> Void) {
        self.pairing = pairing
        self.heartbeat = heartbeat
        self.display = display
        self.logger = logger
        self.onStartStream = onStartStream
        self.onStopStream = onStopStream

        self.heartbeat.onEvent = { [weak self] evt in
            self?.handleHeartbeatEvent(evt)
        }
        self.display.onConnectionTerminated = { [weak self] code in
            self?.handleStreamTerminated(reason: "connection_terminated_\(code)")
        }
    }

    public var state: ClientState {
        lock.lock()
        defer { lock.unlock() }
        return currentState
    }

    @discardableResult
    public func connect(config: SessionConnectConfig) -> Bool {
        let normalizedHost = ScopeNormalizer.normalizeHostAddress(config.hostAddress, localInterface: config.localInterface)
        let normConfig = SessionConnectConfig(
            hostAddress: normalizedHost,
            localInterface: config.localInterface,
            expectedHostUuid: config.expectedHostUuid,
            httpPort: config.httpPort,
            httpsPort: config.httpsPort,
            heartbeatPort: config.heartbeatPort,
            appId: config.appId,
            mode: config.mode,
            codec: config.codec,
            width: config.width,
            height: config.height,
            fps: config.fps,
            bitrateKbps: config.bitrateKbps
        )

        lock.lock()
        activeConfig = normConfig
        launchInFlight = false
        streamStarted = false
        lock.unlock()

        setState(.waitingForHostDisplay, reason: "awaiting_vdd_and_sunshine_ready")
        let sid = UUID().uuidString
        let ok = heartbeat.start(
            host: normalizedHost,
            port: normConfig.heartbeatPort,
            sessionId: sid,
            wantStream: true,
            width: normConfig.width,
            height: normConfig.height,
            fps: normConfig.fps
        )
        if !ok {
            setState(.faulted, reason: "heartbeat_start_failed")
        }
        return ok
    }

    public func disconnect() {
        lock.lock()
        activeConfig = nil
        launchInFlight = false
        let wasStreaming = streamStarted
        streamStarted = false
        lock.unlock()

        heartbeat.sendByeAndStop()
        if wasStreaming { onStopStream() }
        display.clearDisplayImmediate(reason: "user_disconnect")
        setState(.idle, reason: "user_disconnect")
    }

    public func handleSystemWillSleep() {
        lock.lock()
        activeConfig = nil
        launchInFlight = false
        let wasStreaming = streamStarted
        streamStarted = false
        lock.unlock()

        heartbeat.sendSleepAndStop()
        if wasStreaming { onStopStream() }
        display.clearDisplayImmediate(reason: "system_will_sleep")
        setState(.sleeping, reason: "system_will_sleep")
    }

    private func handleHeartbeatEvent(_ evt: HeartbeatEvent) {
        switch evt {
        case .ack(let ack):
            // Strict P0 gate: ONLY proceed to /launch when BOTH vddActive AND streamReady are true!
            guard ack.vddActive && ack.streamReady else {
                logger?.debug("Coordinator", "Host not ready yet (vddActive=\(ack.vddActive), streamReady=\(ack.streamReady), state=\(ack.state)); holding /launch.")
                return
            }

            var configToLaunch: SessionConnectConfig?
            lock.lock()
            if !launchInFlight && !streamStarted, let cfg = activeConfig {
                launchInFlight = true
                configToLaunch = cfg
            }
            lock.unlock()

            guard let cfg = configToLaunch else { return }
            Task { [weak self] in
                await self?.performVerifiedLaunch(cfg: cfg, ack: ack)
            }

        case .vddLost(let reason):
            if reason == "manual_restore" || reason == "host_stopping" {
                handleManualHostStop(reason: "vdd_lost:\(reason)")
            } else {
                heartbeat.stop()
                handleStreamTerminated(reason: "vdd_lost:\(reason)")
            }

        case .timeout(let elapsedMs):
            handleStreamTerminated(reason: "heartbeat_timeout_\(elapsedMs)ms")
        }
    }

    private func handleManualHostStop(reason: String) {
        lock.lock()
        activeConfig = nil
        launchInFlight = false
        let wasStreaming = streamStarted
        streamStarted = false
        lock.unlock()

        heartbeat.stop()
        if wasStreaming { onStopStream() }
        display.clearDisplayImmediate(reason: reason)
        setState(.idle, reason: reason)
    }

    private func finishLaunchAttempt(started: Bool) {
        lock.lock()
        launchInFlight = false
        if started { streamStarted = true }
        lock.unlock()
    }

    private func recordLastServerInfo(_ info: ServerInfo) {
        lock.lock()
        lastServerInfo = info
        lock.unlock()
    }

    private func recordLastNegotiatedConfig(_ cfg: SessionConnectConfig) {
        lock.lock()
        lastNegotiatedConfig = cfg
        lock.unlock()
    }

    private func faultAndStopHeartbeat(reason: String, clearDisplay: Bool = true) {
        lock.lock()
        activeConfig = nil
        launchInFlight = false
        streamStarted = false
        lock.unlock()

        heartbeat.sendByeAndStop()
        if clearDisplay {
            display.clearDisplayImmediate(reason: reason)
        }
        setState(.faulted, reason: reason)
    }

    private func performVerifiedLaunch(cfg: SessionConnectConfig, ack: HeartbeatAck) async {
        // Verify host UUID consistency when expected UUID is pinned
        let ackUuid = ack.hostUuid.uppercased()
        if let expected = cfg.expectedHostUuid, !expected.isEmpty, !ackUuid.isEmpty, expected != ackUuid {
            logger?.error("Coordinator", "Host UUID mismatch (expected=\(expected), actual=\(ackUuid)) -> aborting /launch.")
            faultAndStopHeartbeat(reason: "host_uuid_mismatch")
            return
        }

        let targetUuid = !ackUuid.isEmpty ? ackUuid : (cfg.expectedHostUuid ?? "")
        guard let record = pairing.pairedServerRecord(forHostUuid: targetUuid) else {
            logger?.error("Coordinator", "No paired server certificate found for host UUID=\(targetUuid).")
            faultAndStopHeartbeat(reason: "missing_paired_cert", clearDisplay: false)
            return
        }

        do {
            let info = try await pairing.fetchServerInfo(host: cfg.hostAddress, httpPort: ack.sunshinePort)
            // Validate Sunshine's internal uniqueid against the pinned PairedServerRecord (decoupled from SideSpan hostUuid!)
            if !record.sunshineUniqueId.isEmpty && !info.uniqueId.isEmpty && record.sunshineUniqueId != info.uniqueId.uppercased() {
                throw SessionError.hostUuidMismatch(expected: record.sunshineUniqueId, actual: info.uniqueId)
            }

            recordLastServerInfo(info)

            // Dynamically resolve "Desktop" appId from /applist instead of hardcoding "1"
            let apps = try await pairing.fetchAppList(host: cfg.hostAddress, httpsPort: ack.httpsPort, serverCertPEM: record.serverCertPEM)
            let resolvedAppId = apps.first(where: { $0.title.lowercased() == "desktop" })?.id
                ?? apps.first?.id
                ?? cfg.appId

            let effW = ack.activeWidth ?? cfg.width
            let effH = ack.activeHeight ?? cfg.height
            let effFps = ack.activeFps ?? cfg.fps
            let effCfg = SessionConnectConfig(
                hostAddress: cfg.hostAddress,
                localInterface: cfg.localInterface,
                expectedHostUuid: cfg.expectedHostUuid,
                httpPort: cfg.httpPort,
                httpsPort: cfg.httpsPort,
                heartbeatPort: cfg.heartbeatPort,
                appId: resolvedAppId,
                mode: "\(effW)x\(effH)x\(effFps)",
                codec: cfg.codec,
                width: effW,
                height: effH,
                fps: effFps,
                bitrateKbps: cfg.bitrateKbps
            )
            let fellBack = (effW != cfg.width || effH != cfg.height || effFps != cfg.fps)
            recordLastNegotiatedConfig(effCfg)

            let launch = try await pairing.launchApp(
                host: effCfg.hostAddress,
                appId: resolvedAppId,
                mode: effCfg.mode,
                httpsPort: ack.httpsPort,
                serverCertPEM: record.serverCertPEM,
                currentGame: info.currentGame,
                codecWant444: effCfg.codec.wants444
            )

            // Normalize any Windows Zone ID (e.g. %21) inside rtspSessionUrl to Mac local %<iface>
            let normalizedRTSP = ScopeNormalizer.normalizeRTSPURL(launch.rtspSessionUrl, localInterface: effCfg.localInterface)
            let started = onStartStream(normalizedRTSP, launch, effCfg)
            finishLaunchAttempt(started: started)

            if started {
                let reason = fellBack ? "stream_started_fallback:\(effW)x\(effH)@\(effFps)" : "stream_started"
                setState(.streaming, reason: reason)
            } else {
                faultAndStopHeartbeat(reason: "stream_start_failed")
            }
        } catch {
            logger?.error("Coordinator", "Verified launch failed: \(error.localizedDescription)")
            faultAndStopHeartbeat(reason: "launch_failed")
        }
    }

    private func handleStreamTerminated(reason: String) {
        lock.lock()
        let wasStreaming = streamStarted
        streamStarted = false
        launchInFlight = false
        lock.unlock()

        if wasStreaming { onStopStream() }
        display.clearDisplayImmediate(reason: reason)
        setState(autoReconnectEnabled ? .reconnecting : .idle, reason: reason)
    }

    private func setState(_ next: ClientState, reason: String) {
        lock.lock()
        let changed = (currentState != next)
        currentState = next
        lock.unlock()
        if changed {
            logger?.info("Coordinator", "State -> \(next.rawValue) (\(reason))")
            onStateChanged?(next, reason)
        }
    }
}
