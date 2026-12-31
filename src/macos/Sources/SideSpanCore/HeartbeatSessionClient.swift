import Foundation
import Network

public protocol HeartbeatTransportProtocol: AnyObject {
    var onEvent: ((HeartbeatEvent) -> Void)? { get set }
    func start(host: String, port: UInt16, sessionId: String, wantStream: Bool, width: Int?, height: Int?, fps: Int?) -> Bool
    func setWantStream(_ wantStream: Bool)
    func sendByeAndStop()
    func sendSleepAndStop()
    func stop()
}

public extension HeartbeatTransportProtocol {
    func start(host: String, port: UInt16, sessionId: String, wantStream: Bool) -> Bool {
        return start(host: host, port: port, sessionId: sessionId, wantStream: wantStream, width: nil, height: nil, fps: nil)
    }
}

/// JSON codec strictly aligned to Windows SideSpan.Core HeartbeatServer contract.
public enum HeartbeatCodec {
    public static func encodeHeartbeat(seq: Int64, sessionId: String, wantStream: Bool, width: Int? = nil, height: Int? = nil, fps: Int? = nil) -> String {
        var obj: [String: Any] = [
            "type": "hb",
            "seq": seq,
            "sessionId": sessionId,
            "wantStream": wantStream
        ]
        if let w = width, let h = height {
            obj["width"] = w
            obj["height"] = h
        }
        if let f = fps {
            obj["fps"] = f
        }
        return encodeJSONLine(obj)
    }

    public static func encodeBye(sessionId: String) -> String {
        return encodeJSONLine(["type": "bye", "sessionId": sessionId])
    }

    public static func encodeSleep(sessionId: String) -> String {
        return encodeJSONLine(["type": "sleep", "sessionId": sessionId])
    }

    public static func decodeServerMessage(_ line: String) -> HeartbeatEvent? {
        guard let data = line.trimmingCharacters(in: .whitespacesAndNewlines).data(using: .utf8),
              let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let type = (obj["type"] as? String)?.lowercased() else {
            return nil
        }

        switch type {
        case "ack":
            let seq = (obj["seq"] as? NSNumber)?.int64Value ?? 0
            let vddActive = (obj["vddActive"] as? Bool) ?? false
            let streamReady = (obj["streamReady"] as? Bool) ?? false
            let sunshinePort = (obj["sunshinePort"] as? NSNumber)?.intValue ?? 48989
            let httpsPort = (obj["httpsPort"] as? NSNumber)?.intValue ?? 48984
            let hostUuid = (obj["hostUuid"] as? String) ?? ""
            let state = (obj["state"] as? String) ?? ""
            let activeWidth = (obj["activeWidth"] as? NSNumber)?.intValue
            let activeHeight = (obj["activeHeight"] as? NSNumber)?.intValue
            let activeFps = (obj["activeFps"] as? NSNumber)?.intValue
            return .ack(HeartbeatAck(
                seq: seq,
                vddActive: vddActive,
                streamReady: streamReady,
                sunshinePort: sunshinePort,
                httpsPort: httpsPort,
                hostUuid: hostUuid,
                state: state,
                activeWidth: activeWidth,
                activeHeight: activeHeight,
                activeFps: activeFps
            ))
        case "vdd_lost":
            let reason = (obj["reason"] as? String) ?? "unknown"
            return .vddLost(reason: reason)
        default:
            return nil
        }
    }

    private static func encodeJSONLine(_ dict: [String: Any]) -> String {
        guard let data = try? JSONSerialization.data(withJSONObject: dict, options: [.sortedKeys]),
              let str = String(data: data, encoding: .utf8) else {
            return "{\"type\":\"hb\"}\n"
        }
        return str + "\n"
    }
}

/// Dual-stack (AF_INET + AF_INET6 + if_nametoindex) 1 Hz UDP heartbeat client.
public final class HeartbeatSessionClient: HeartbeatTransportProtocol, @unchecked Sendable {
    private let timeoutMs: Int
    private let intervalMs: Int
    private let logger: DiagnosticLogger?
    private let recvQueue = DispatchQueue(label: "dev.sidespan.hb.recv")
    private let timerQueue = DispatchQueue(label: "dev.sidespan.hb.timer")
    private let lock = NSLock()

    private var sock: Int32 = -1
    private var destStorage = sockaddr_storage()
    private var destLen: socklen_t = 0
    private var sessionId = ""
    private var wantStream = true
    private var requestedWidth: Int? = nil
    private var requestedHeight: Int? = nil
    private var requestedFps: Int? = nil
    private var seq: Int64 = 0
    private var running = false
    private var sendTimer: DispatchSourceTimer?
    private var startedAtNs: UInt64 = 0
    private var lastAckAtNs: UInt64 = 0
    private var sawAnyAck = false
    private var firedTerminal = false

    public var onEvent: ((HeartbeatEvent) -> Void)?

    public init(timeoutMs: Int = 4000, intervalMs: Int = 1000, logger: DiagnosticLogger? = nil) {
        self.timeoutMs = timeoutMs
        self.intervalMs = max(100, intervalMs)
        self.logger = logger
    }

    deinit {
        stop()
    }

    public func start(host: String, port: UInt16 = 48995, sessionId: String, wantStream: Bool, width: Int? = nil, height: Int? = nil, fps: Int? = nil) -> Bool {
        stop()
        lock.lock()
        defer { lock.unlock() }

        let isIPv6 = host.contains(":")
        var storage = sockaddr_storage()
        var addrLen: socklen_t = 0
        let fd: Int32

        if isIPv6 {
            let parts = host.split(separator: "%", maxSplits: 1, omittingEmptySubsequences: false)
            let addrPart = String(parts[0])
            let scopeName = parts.count > 1 ? String(parts[1]) : ""

            var addr6 = sockaddr_in6()
            addr6.sin6_len = UInt8(MemoryLayout<sockaddr_in6>.size)
            addr6.sin6_family = sa_family_t(AF_INET6)
            addr6.sin6_port = port.bigEndian
            guard inet_pton(AF_INET6, addrPart, &addr6.sin6_addr) == 1 else {
                logger?.error("Heartbeat", "Invalid IPv6 host: \(host)")
                return false
            }
            if !scopeName.isEmpty {
                addr6.sin6_scope_id = if_nametoindex(scopeName)
            }
            fd = socket(AF_INET6, SOCK_DGRAM, IPPROTO_UDP)
            guard fd >= 0 else { return false }
            _ = withUnsafePointer(to: &addr6) { memcpy(&storage, $0, MemoryLayout<sockaddr_in6>.size) }
            addrLen = socklen_t(MemoryLayout<sockaddr_in6>.size)
        } else {
            var addr4 = sockaddr_in()
            addr4.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            addr4.sin_family = sa_family_t(AF_INET)
            addr4.sin_port = port.bigEndian
            guard inet_pton(AF_INET, host, &addr4.sin_addr) == 1 else {
                logger?.error("Heartbeat", "Invalid IPv4 host: \(host)")
                return false
            }
            fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
            guard fd >= 0 else { return false }
            _ = withUnsafePointer(to: &addr4) { memcpy(&storage, $0, MemoryLayout<sockaddr_in>.size) }
            addrLen = socklen_t(MemoryLayout<sockaddr_in>.size)
        }

        var tv = timeval(tv_sec: 0, tv_usec: 200_000)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        self.sock = fd
        self.destStorage = storage
        self.destLen = addrLen
        self.sessionId = sessionId
        self.wantStream = wantStream
        self.requestedWidth = width
        self.requestedHeight = height
        self.requestedFps = fps
        self.seq = 0
        self.running = true
        self.sawAnyAck = false
        self.firedTerminal = false
        self.startedAtNs = DispatchTime.now().uptimeNanoseconds
        self.lastAckAtNs = self.startedAtNs

        sendRawLocked(HeartbeatCodec.encodeHeartbeat(seq: 0, sessionId: sessionId, wantStream: wantStream, width: width, height: height, fps: fps))

        recvQueue.async { [weak self] in self?.receiveLoop(id: sessionId) }

        let timer = DispatchSource.makeTimerSource(queue: timerQueue)
        timer.schedule(deadline: .now() + .milliseconds(intervalMs), repeating: .milliseconds(intervalMs), leeway: .milliseconds(25))
        timer.setEventHandler { [weak self] in self?.tick() }
        timer.resume()
        self.sendTimer = timer
        return true
    }

    // ACK and timeout may race. Take ownership of the continuation exactly once.
    private final class PendingProbe: @unchecked Sendable {
        private let lock = NSLock()
        private var continuation: CheckedContinuation<HeartbeatAck?, Never>?

        init(_ continuation: CheckedContinuation<HeartbeatAck?, Never>) {
            self.continuation = continuation
        }

        func finish(_ result: HeartbeatAck?, client: HeartbeatSessionClient) {
            lock.lock()
            let pending = continuation
            continuation = nil
            lock.unlock()
            guard let pending = pending else { return }
            client.stop()
            pending.resume(returning: result)
        }
    }

    public func probeHostUuid(host: String, port: UInt16, timeoutMs: Int = 2000) async -> HeartbeatAck? {
        let probe = HeartbeatSessionClient(timeoutMs: timeoutMs, intervalMs: timeoutMs + 1000)
        return await withCheckedContinuation { continuation in
            let pending = PendingProbe(continuation)
            probe.onEvent = { [weak probe] event in
                if let probe = probe, case .ack(let ack) = event, !ack.hostUuid.isEmpty {
                    pending.finish(ack, client: probe)
                }
            }
            if !probe.start(host: host, port: port, sessionId: UUID().uuidString, wantStream: false) {
                pending.finish(nil, client: probe)
            }
            DispatchQueue.global().asyncAfter(deadline: .now() + .milliseconds(timeoutMs)) {
                pending.finish(nil, client: probe)
            }
        }
    }

    public func setWantStream(_ wantStream: Bool) {
        lock.lock()
        self.wantStream = wantStream
        lock.unlock()
    }

    public func sendByeAndStop() {
        lock.lock()
        if sock >= 0 {
            let msg = HeartbeatCodec.encodeBye(sessionId: sessionId)
            sendRawLocked(msg)
            sendRawLocked(msg)
        }
        lock.unlock()
        stop()
    }

    public func sendSleepAndStop() {
        lock.lock()
        if sock >= 0 {
            let msg = HeartbeatCodec.encodeSleep(sessionId: sessionId)
            sendRawLocked(msg)
            sendRawLocked(msg)
        }
        lock.unlock()
        stop()
    }

    public func stop() {
        lock.lock()
        running = false
        let timer = sendTimer
        sendTimer = nil
        let fd = sock
        sock = -1
        lock.unlock()

        timer?.cancel()
        if fd >= 0 { close(fd) }
    }

    private func tick() {
        var timeoutMsToFire: Int?
        lock.lock()
        guard running, sock >= 0 else { lock.unlock(); return }
        seq += 1
        sendRawLocked(HeartbeatCodec.encodeHeartbeat(seq: seq, sessionId: sessionId, wantStream: wantStream, width: requestedWidth, height: requestedHeight, fps: requestedFps))

        let now = DispatchTime.now().uptimeNanoseconds
        let base = sawAnyAck ? lastAckAtNs : startedAtNs
        let elapsed = Int((now >= base ? now - base : 0) / 1_000_000)
        if !firedTerminal && ((sawAnyAck && elapsed >= timeoutMs) || (!sawAnyAck && elapsed >= timeoutMs * 2)) {
            firedTerminal = true
            timeoutMsToFire = elapsed
        }
        lock.unlock()

        if let ms = timeoutMsToFire {
            onEvent?(.timeout(elapsedMs: ms))
        }
    }

    private func receiveLoop(id: String) {
        var buf = [UInt8](repeating: 0, count: 2048)
        while true {
            lock.lock()
            let fd = sock
            let active = running && sessionId == id
            lock.unlock()
            guard active, fd >= 0 else { break }

            let n = recv(fd, &buf, buf.count - 1, 0)
            if n <= 0 { continue }
            buf[n] = 0
            let line = String(cString: buf)
            guard let evt = HeartbeatCodec.decodeServerMessage(line) else { continue }

            switch evt {
            case .ack:
                lock.lock()
                guard running && sessionId == id else { lock.unlock(); return }
                firedTerminal = false
                sawAnyAck = true
                lastAckAtNs = DispatchTime.now().uptimeNanoseconds
                lock.unlock()
                onEvent?(evt)
            case .vddLost:
                var shouldFire = false
                lock.lock()
                guard running && sessionId == id else { lock.unlock(); return }
                if let json = try? JSONSerialization.jsonObject(with: Data(line.utf8)) as? [String: Any],
                   let target = json["sessionId"] as? String, !target.isEmpty, target != id {
                    lock.unlock()
                    continue
                }
                if !firedTerminal {
                    firedTerminal = true
                    shouldFire = true
                }
                lock.unlock()
                if shouldFire { onEvent?(evt) }
                return
            case .timeout:
                break
            }
        }
    }

    private func sendRawLocked(_ text: String) {
        guard sock >= 0 else { return }
        var ss = destStorage
        let len = destLen
        text.utf8.withContiguousStorageIfAvailable { buf in
            withUnsafePointer(to: &ss) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                    _ = sendto(sock, buf.baseAddress, buf.count, 0, sa, len)
                }
            }
        }
    }
}
