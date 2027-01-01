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
    private let lock = NSRecursiveLock()
    private let streamLifecycleQueue = DispatchQueue(label: "dev.sidespan.stream.lifecycle")
    private var sessionGeneration: UInt64 = 0
    private var activeLaunchTask: Task<Void, Never>?
    private var readyDeadline: DispatchWorkItem?
    private var reconnectHardDeadline: DispatchWorkItem?
    private let maxReconnectDuration: TimeInterval
    private var expiresAt: TimeInterval? { retryStart.map { $0 + maxReconnectDuration } }
    private var expired: Bool { expiresAt.map { ProcessInfo.processInfo.systemUptime >= $0 } ?? false }

    private func endRetry() {
        reconnectHardDeadline?.cancel()
        reconnectHardDeadline = nil
        retryStart = nil
    }
    private var retry: DispatchWorkItem?
    private var attempts = 0
    private var retryStart: TimeInterval?
    private let readyTimeout: TimeInterval
    private var sleepConfig: SessionConnectConfig?

    private func invalidate() {
        sessionGeneration &+= 1
        activeLaunchTask?.cancel()
        readyDeadline?.cancel()
        retry?.cancel()
        retry = nil
        launchInFlight = false
        if streamStarted { streamLifecycleQueue.async(execute: DispatchWorkItem(block: onStopStream)) }
        streamStarted = false
    }

    private func isCurrentGeneration(_ gen: UInt64) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return gen == sessionGeneration && !expired && !Task.isCancelled
    }

    private var activeConfig: SessionConnectConfig?
    private var launchInFlight = false
    private var streamStarted = false
    private var currentState: ClientState = .idle
    public private(set) var lastServerInfo: ServerInfo?
    public private(set) var lastNegotiatedConfig: SessionConnectConfig?
    private var allowReconnect = true
    public var autoReconnectEnabled: Bool {
        get { lock.lock(); defer { lock.unlock() }; return allowReconnect }
        set {
            lock.lock()
            defer { lock.unlock() }
            allowReconnect = newValue
            if !newValue && (retry != nil || (attempts > 0 && currentState == .waitingForHostDisplay)) {
                disconnect()
            }
        }
    }

    public var onStateChanged: ((ClientState, String) -> Void)?

    public init(pairing: PairingClientProtocol,
                heartbeat: HeartbeatTransportProtocol,
                display: VideoDisplayProtocol,
                logger: DiagnosticLogger? = nil,
                readyTimeout: TimeInterval = 30,
                maxReconnectDuration: TimeInterval = 60,
                onStartStream: @escaping (String, LaunchResult, SessionConnectConfig) -> Bool,
                onStopStream: @escaping () -> Void) {
        self.pairing = pairing
        self.heartbeat = heartbeat
        self.display = display
        self.logger = logger
        self.readyTimeout = readyTimeout
        self.maxReconnectDuration = maxReconnectDuration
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
        lock.lock()
        defer { lock.unlock() }
        sleepConfig = nil
        attempts = 0
        endRetry()
        return begin(config)
    }

    private func begin(_ config: SessionConnectConfig) -> Bool {
        if activeConfig != nil && retry == nil { heartbeat.sendByeAndStop() }
        invalidate()
        let gen = sessionGeneration
        let remaining = retryStart.map { maxReconnectDuration - (ProcessInfo.processInfo.systemUptime - $0) } ?? .infinity
        let timeout = DispatchWorkItem { [weak self] in
            guard let self = self else { return }
            self.lock.lock()
            defer { self.lock.unlock() }
            if self.sessionGeneration == gen && self.currentState == .waitingForHostDisplay && !self.launchInFlight {
                self.faultAndStopHeartbeat(reason: remaining <= self.readyTimeout ? "reconnect_exhausted" : "host_ready_timeout")
            }
        }
        readyDeadline = timeout
        DispatchQueue.global().asyncAfter(deadline: .now() + min(readyTimeout, max(0, remaining)), execute: timeout)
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

        activeConfig = normConfig
        lastNegotiatedConfig = nil
        lastServerInfo = nil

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
            if attempts > 0 { handleStreamTerminated(reason: "heartbeat_start_failed") }
            else { faultAndStopHeartbeat(reason: "heartbeat_start_failed") }
        }
        return ok
    }

    public func disconnect() {
        lock.lock()
        defer { lock.unlock() }
        sleepConfig = nil
        invalidate()
        endRetry()
        activeConfig = nil
        heartbeat.sendByeAndStop()
        display.clearDisplayImmediate(reason: "user_disconnect")
        setState(.idle, reason: "user_disconnect")
    }

    @discardableResult
    public func handleSystemWillSleep() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        guard [.streaming, .waitingForHostDisplay, .reconnecting].contains(currentState) else { return false }
        sleepConfig = activeConfig
        invalidate()
        endRetry()
        activeConfig = nil
        heartbeat.sendSleepAndStop()
        display.clearDisplayImmediate(reason: "system_will_sleep")
        setState(.sleeping, reason: "system_will_sleep")
        return true
    }

    private func handleHeartbeatEvent(_ evt: HeartbeatEvent) {
        lock.lock()
        defer {
            lock.unlock()
            if case .vddLost = evt { streamLifecycleQueue.sync {} }
        }
        guard activeConfig != nil, retry == nil else { return }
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
            defer { lock.unlock() }

            guard let cfg = configToLaunch else { return }
            readyDeadline?.cancel()
            let generation = sessionGeneration
            let limit = expiresAt
            let previous = activeLaunchTask
            activeLaunchTask = Task { [weak self] in
                await previous?.value
                guard self?.isCurrentGeneration(generation) == true else { return }
                await RequestBudget.$expiresAt.withValue(limit) {
                    await self?.performVerifiedLaunch(cfg: cfg, ack: ack, generation: generation)
                }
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

    // Called with the event lock held. Drain stop callbacks without holding the state lock.
    private func handleManualHostStop(reason: String) {
        invalidate()
        endRetry()
        activeConfig = nil
        heartbeat.stop()
        display.clearDisplayImmediate(reason: reason)
        setState(.idle, reason: reason)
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

    private func faultAndStopHeartbeat(reason: String, clearDisplay: Bool = true, generation: UInt64? = nil) {
        lock.lock()
        defer { lock.unlock() }
        if let generation = generation, generation != sessionGeneration { return }
        invalidate()
        endRetry()
        activeConfig = nil
        heartbeat.sendByeAndStop()
        if clearDisplay {
            display.clearDisplayImmediate(reason: reason)
        }
        setState(.faulted, reason: reason)
    }

    private func performVerifiedLaunch(cfg: SessionConnectConfig, ack: HeartbeatAck, generation: UInt64) async {
        // Verify host UUID consistency when expected UUID is pinned
        let ackUuid = ack.hostUuid.uppercased()
        if let expected = cfg.expectedHostUuid, !expected.isEmpty, !ackUuid.isEmpty, expected != ackUuid {
            logger?.error("Coordinator", "Host UUID mismatch (expected=\(expected), actual=\(ackUuid)) -> aborting /launch.")
            faultAndStopHeartbeat(reason: "host_uuid_mismatch", generation: generation)
            return
        }

        guard isCurrentGeneration(generation) else { return }
        let targetUuid = !ackUuid.isEmpty ? ackUuid : (cfg.expectedHostUuid ?? "")
        guard let record = pairing.pairedServerRecord(forHostUuid: targetUuid) else {
            logger?.error("Coordinator", "No paired server certificate found for host UUID=\(targetUuid).")
            faultAndStopHeartbeat(reason: "missing_paired_cert", clearDisplay: false, generation: generation)
            return
        }

        do {
            let info = try await pairing.fetchServerInfo(host: cfg.hostAddress, httpPort: ack.sunshinePort)
            guard isCurrentGeneration(generation) else { return }
            // Validate Sunshine's internal uniqueid against the pinned PairedServerRecord (decoupled from SideSpan hostUuid!)
            if !record.sunshineUniqueId.isEmpty && !info.uniqueId.isEmpty && record.sunshineUniqueId != info.uniqueId.uppercased() {
                throw SessionError.hostUuidMismatch(expected: record.sunshineUniqueId, actual: info.uniqueId)
            }

            recordLastServerInfo(info)

            // Dynamically resolve "Desktop" appId from /applist instead of hardcoding "1"
            let apps = try await pairing.fetchAppList(host: cfg.hostAddress, httpsPort: ack.httpsPort, serverCertPEM: record.serverCertPEM)
            guard isCurrentGeneration(generation) else { return }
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

            guard isCurrentGeneration(generation) else { return }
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
            guard isCurrentGeneration(generation) else {
                // Remote cleanup must survive cancellation of the expired launch task.
                await Task { [pairing] in
                    await RequestBudget.$expiresAt.withValue(ProcessInfo.processInfo.systemUptime + 3) {
                        await pairing.cancelSession(host: cfg.hostAddress, httpsPort: ack.httpsPort, serverCertPEM: record.serverCertPEM)
                    }
                }.value
                return
            }
            let normalizedRTSP = ScopeNormalizer.normalizeRTSPURL(launch.rtspSessionUrl, localInterface: effCfg.localInterface)
            let started = await withCheckedContinuation { continuation in
                streamLifecycleQueue.async {
                    let ok = self.isCurrentGeneration(generation) && self.onStartStream(normalizedRTSP, launch, effCfg)
                    self.lock.lock()
                    let current = generation == self.sessionGeneration && !self.expired
                    if current && ok { self.streamStarted = true }
                    self.lock.unlock()
                    if ok && !current { self.onStopStream() }
                    continuation.resume(returning: ok && current)
                }
            }
            guard isCurrentGeneration(generation) else {
                // Remote cleanup must survive cancellation of the expired launch task.
                await Task { [pairing] in
                    await RequestBudget.$expiresAt.withValue(ProcessInfo.processInfo.systemUptime + 3) {
                        await pairing.cancelSession(host: cfg.hostAddress, httpsPort: ack.httpsPort, serverCertPEM: record.serverCertPEM)
                    }
                }.value
                return
            }
            complete(generation, started: started, reason: fellBack ? "stream_started_fallback:\(effW)x\(effH)@\(effFps)" : "stream_started")
        } catch {
            guard isCurrentGeneration(generation) else { return }
            logger?.error("Coordinator", "Verified launch failed: \(error.localizedDescription)")
            complete(generation, started: false, reason: "launch_failed")
        }
    }

    private func complete(_ gen: UInt64, started: Bool, reason: String) {
        lock.lock()
        defer { lock.unlock() }
        guard sessionGeneration == gen && !expired else { return }
        launchInFlight = false
        if started {
            attempts = 0
            endRetry()
            setState(.streaming, reason: reason)
        } else if attempts > 0 {
            handleStreamTerminated(reason: reason)
        } else {
            faultAndStopHeartbeat(reason: reason == "launch_failed" ? reason : "stream_start_failed")
        }
    }

    public func resumeAfterWake(restore: Bool) {
        lock.lock()
        defer { lock.unlock() }
        guard currentState == .sleeping else { return }
        defer { sleepConfig = nil }
        if restore, let config = sleepConfig { connect(config: config) }
        else { setState(.idle, reason: "wake") }
    }

    private func handleStreamTerminated(reason: String) {
        lock.lock()
        defer { lock.unlock() }
        guard let cfg = activeConfig, retry == nil else { return }
        if reason.hasPrefix("connection_terminated_") && !streamStarted && !launchInFlight { return }
        invalidate()
        heartbeat.sendByeAndStop()
        display.clearDisplayImmediate(reason: reason)
        guard autoReconnectEnabled else {
            endRetry()
            activeConfig = nil
            setState(.idle, reason: reason)
            return
        }
        let now = ProcessInfo.processInfo.systemUptime
        if retryStart == nil {
            retryStart = now
            let hard = DispatchWorkItem { [weak self] in
                guard let self = self else { return }
                self.lock.lock()
                defer { self.lock.unlock() }
                if self.retryStart == now {
                    self.faultAndStopHeartbeat(reason: "reconnect_exhausted")
                }
            }
            reconnectHardDeadline = hard
            DispatchQueue.global().asyncAfter(deadline: .now() + maxReconnectDuration, execute: hard)
        }
        let delay = [1.0, 2, 4, 6, 8][min(attempts, 4)]
        guard attempts < 8, !expired else {
            faultAndStopHeartbeat(reason: "reconnect_exhausted")
            return
        }
        attempts += 1
        let gen = sessionGeneration
        let work = DispatchWorkItem { [weak self] in
            guard let self = self else { return }
            self.lock.lock()
            defer { self.lock.unlock() }
            if self.sessionGeneration == gen && self.autoReconnectEnabled { _ = self.begin(cfg) }
        }
        retry = work
        setState(.reconnecting, reason: reason)
        DispatchQueue.global().asyncAfter(deadline: .now() + delay, execute: work)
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
