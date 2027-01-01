import Foundation
import Network
import CMoonlightBridge
#if canImport(SideSpanCore)
import SideSpanCore
#endif

setbuf(stdout, nil)
setbuf(stderr, nil)

private var passedCount = 0
private var failedCount = 0

private func expect(_ condition: Bool, _ name: String, _ detail: String = "") {
    if condition {
        passedCount += 1
        print("  [PASS] \(name)")
    } else {
        failedCount += 1
        print("  [FAIL] \(name)\(detail.isEmpty ? "" : " — \(detail)")")
    }
}

private func waitUntil(_ timeoutMs: Int = 2000, _ predicate: () -> Bool) -> Bool {
    let deadline = Date().addingTimeInterval(Double(timeoutMs) / 1000.0)
    while Date() < deadline {
        if predicate() { return true }
        Thread.sleep(forTimeInterval: 0.01)
    }
    return predicate()
}

// MARK: - Mocks

private final class MockPairingClient: PairingClientProtocol {
    var blockLaunch: DispatchSemaphore?
    let cancelledRemote = DispatchSemaphore(value: 0)
    var launchCalls = 0
    var lastLaunchedAppId: String?
    var lastLaunchedMode: String?
    var returnedRTSP = "rtspenc://[fe80::93da:d860:8c52:19ba%21]:48010"
    var serverInfoUuid = "SUNSHINE-INTERNAL-UUID"
    var appList: [AppEntry] = [AppEntry(id: "42", title: "Other"), AppEntry(id: "881448767", title: "Desktop")]
    var recordsByUuid: [String: PairedServerRecord] = [
        "HOST-UUID-1": PairedServerRecord(sunshineUniqueId: "SUNSHINE-INTERNAL-UUID", serverCertPEM: Data("DUMMY-CERT".utf8), hostName: "Y7000P")
    ]

    func fetchServerInfo(host: String, httpPort: Int) async throws -> ServerInfo {
        return ServerInfo(
            hostname: "Y7000P",
            uniqueId: serverInfoUuid,
            appVersion: "7.1.431.-1",
            gfeVersion: "",
            httpsPort: 48984,
            pairStatus: 1,
            currentGame: 0,
            serverCodecModeSupport: 0
        )
    }

    func fetchAppList(host: String, httpsPort: Int, serverCertPEM: Data) async throws -> [AppEntry] {
        return appList
    }

    func launchApp(host: String, appId: String, mode: String, httpsPort: Int, serverCertPEM: Data,
                   currentGame: Int, codecWant444: Bool) async throws -> LaunchResult {
        launchCalls += 1
        if let gate = blockLaunch {
            await withCheckedContinuation { done in
                DispatchQueue.global().async {
                    _ = gate.wait(timeout: .now() + 2)
                    done.resume()
                }
            }
        }
        lastLaunchedAppId = appId
        lastLaunchedMode = mode
        return LaunchResult(rtspSessionUrl: returnedRTSP, riKey: Data(repeating: 1, count: 16), riKeyId: 1, riKeyIv: Data(repeating: 0, count: 16))
    }

    func cancelSession(host: String, httpsPort: Int, serverCertPEM: Data) async { cancelledRemote.signal() }

    func pairedServerRecord(forHostUuid uuid: String) -> PairedServerRecord? {
        return recordsByUuid[uuid.uppercased()]
    }

    func pairedServerCert(forHostUuid uuid: String) -> Data? {
        return pairedServerRecord(forHostUuid: uuid)?.serverCertPEM
    }
}

private final class MockHeartbeatTransport: HeartbeatTransportProtocol {
    var onEvent: ((HeartbeatEvent) -> Void)?
    var sentBye = 0
    var sentSleep = 0
    var stopped = 0
    var starts = 0
    var startedHost: String?
    var startedWidth: Int?
    var startedHeight: Int?
    var startedFps: Int?

    func start(host: String, port: UInt16, sessionId: String, wantStream: Bool, width: Int?, height: Int?, fps: Int?) -> Bool {
        starts += 1
        startedHost = host
        startedWidth = width
        startedHeight = height
        startedFps = fps
        return true
    }

    func setWantStream(_ wantStream: Bool) {}
    func sendByeAndStop() { sentBye += 1 }
    func sendSleepAndStop() { sentSleep += 1 }
    func stop() { stopped += 1 }
}

private final class MockVideoDisplay: VideoDisplayProtocol {
    var onStatsUpdated: ((StreamStats) -> Void)?
    var onConnectionTerminated: ((Int32) -> Void)?
    var clearCalls: [String] = []

    func clearDisplayImmediate(reason: String) {
        clearCalls.append(reason)
    }

    func recoverPipeline(reason: String, removeImage: Bool) {}
}

// MARK: - Helpers for Dual-Stack Loopback UDP Test

private func runLoopbackUdpRoundTrip(isIPv6: Bool, name: String) {
    let family = isIPv6 ? AF_INET6 : AF_INET
    let srv = socket(family, SOCK_DGRAM, IPPROTO_UDP)
    guard srv >= 0 else {
        expect(false, name, "socket() failed")
        return
    }
    defer { close(srv) }

    var port: UInt16 = 0
    if isIPv6 {
        var addr = sockaddr_in6()
        addr.sin6_len = UInt8(MemoryLayout<sockaddr_in6>.size)
        addr.sin6_family = sa_family_t(AF_INET6)
        addr.sin6_port = 0
        addr.sin6_addr = in6addr_loopback
        let rc = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(srv, $0, socklen_t(MemoryLayout<sockaddr_in6>.size)) }
        }
        guard rc == 0 else { expect(false, name, "bind6 failed"); return }
        var len = socklen_t(MemoryLayout<sockaddr_in6>.size)
        _ = withUnsafeMutablePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(srv, $0, &len) }
        }
        port = UInt16(bigEndian: addr.sin6_port)
    } else {
        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = 0
        addr.sin_addr = in_addr(s_addr: inet_addr("127.0.0.1"))
        let rc = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(srv, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        guard rc == 0 else { expect(false, name, "bind4 failed"); return }
        var len = socklen_t(MemoryLayout<sockaddr_in>.size)
        _ = withUnsafeMutablePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(srv, $0, &len) }
        }
        port = UInt16(bigEndian: addr.sin_port)
    }

    var tv = timeval(tv_sec: 2, tv_usec: 0)
    setsockopt(srv, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

    // The one-shot identity lookup must never request a virtual screen.
    let probed = DispatchSemaphore(value: 0)
    let probePort = port
    Task.detached {
        let ack = await HeartbeatSessionClient().probeHostUuid(host: isIPv6 ? "::1" : "127.0.0.1", port: probePort)
        if ack?.hostUuid == "PROBE-ID", ack?.sunshinePort == 49001, ack?.httpsPort == 49002 {
            probed.signal()
        }
    }
    var packet = [UInt8](repeating: 0, count: 1024)
    var sender = sockaddr_storage()
    var length = socklen_t(MemoryLayout<sockaddr_storage>.size)
    let count = withUnsafeMutablePointer(to: &sender) {
        $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
            recvfrom(srv, &packet, packet.count, 0, $0, &length)
        }
    }
    let body = String(decoding: packet.prefix(max(count, 0)), as: UTF8.self)
    expect(body.contains(#""wantStream":false"#), "\(name) probe never requests streaming")
    let ackData = Data(#"{"type":"ack","seq":0,"hostUuid":"PROBE-ID","sunshinePort":49001,"httpsPort":49002,"vddActive":false,"streamReady":false,"state":"waitingformac"}"#.utf8)
    ackData.withUnsafeBytes { bytes in
        _ = withUnsafePointer(to: &sender) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                sendto(srv, bytes.baseAddress, bytes.count, 0, $0, length)
            }
        }
    }
    expect(probed.wait(timeout: .now() + 2) == .success, "\(name) real host UUID and advertised ports")

    let gotAck = DispatchSemaphore(value: 0)
    var ackMatched = false
    let expired = DispatchSemaphore(value: 0)
    let lost = DispatchSemaphore(value: 0)
    let client = HeartbeatSessionClient(timeoutMs: 120, intervalMs: 60)
    client.onEvent = { evt in
        if case .timeout = evt { expired.signal() }
        if case .vddLost = evt { lost.signal() }
        if case let .ack(ack) = evt, ack.vddActive && ack.streamReady && ack.hostUuid == "TEST-UUID" {
            ackMatched = true
            gotAck.signal()
        }
    }

    let ok = client.start(host: isIPv6 ? "::1" : "127.0.0.1", port: port, sessionId: "loop-1", wantStream: true)
    expect(ok, "\(name) client start")

    var buf = [UInt8](repeating: 0, count: 1024)
    var peer = sockaddr_storage()
    var peerLen = socklen_t(MemoryLayout<sockaddr_storage>.size)
    let n = withUnsafeMutablePointer(to: &peer) {
        $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
            recvfrom(srv, &buf, buf.count - 1, 0, $0, &peerLen)
        }
    }
    var gotHb = false
    if n > 0 {
        buf[n] = 0
        let msg = String(cString: buf)
        gotHb = msg.contains("\"type\":\"hb\"") && msg.contains("\"wantStream\":true") && msg.contains("\"sessionId\":\"loop-1\"")
        let reply = "{\"type\":\"ack\",\"seq\":0,\"vddActive\":true,\"streamReady\":true,\"sunshinePort\":48989,\"httpsPort\":48984,\"hostUuid\":\"TEST-UUID\",\"state\":\"streaming\"}\n"
        func respond(_ line: String) {
            line.utf8.withContiguousStorageIfAvailable { p in
                _ = withUnsafePointer(to: &peer) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        sendto(srv, p.baseAddress, p.count, 0, $0, peerLen)
                    }
                }
            }
        }
        expect(expired.wait(timeout: .now() + 1) == .success, "\(name) initial timeout fires")
        respond(reply)
        expect(gotAck.wait(timeout: .now() + 1) == .success, "\(name) timeout followed by ACK")
        respond(#"{"type":"vdd_lost","sessionId":"stale","reason":"old"}"#)
        expect(lost.wait(timeout: .now() + 0.04) == .timedOut, "\(name) rejects stale loss")
        respond(#"{"type":"vdd_lost","sessionId":"loop-1","reason":"manual_restore"}"#)
        expect(lost.wait(timeout: .now() + 1) == .success, "\(name) ACK re-arms terminal event")
    }
    client.stop()
    expect(gotHb && ackMatched, "\(name) round-trip hb->ack")
}

// MARK: - Optional Cross-Machine Smoke Mode

if CommandLine.arguments.contains("--hb-smoke") {
    guard let hostIdx = CommandLine.arguments.firstIndex(of: "--host"), hostIdx + 1 < CommandLine.arguments.count,
          let portIdx = CommandLine.arguments.firstIndex(of: "--port"), portIdx + 1 < CommandLine.arguments.count,
          let port = UInt16(CommandLine.arguments[portIdx + 1]) else {
        print("Usage: SideSpanCoreTests --hb-smoke --host <addr> --port <port>")
        exit(2)
    }
    let host = CommandLine.arguments[hostIdx + 1]
    let done = DispatchSemaphore(value: 0)
    var sawWaitAck = false
    var sawReadyAck = false
    var sawVddLost = false
    let client = HeartbeatSessionClient(timeoutMs: 4000, intervalMs: 300)
    client.onEvent = { evt in
        switch evt {
        case .ack(let ack):
            print("[SMOKE] ACK seq=\(ack.seq) vddActive=\(ack.vddActive) streamReady=\(ack.streamReady) state=\(ack.state) uuid=\(ack.hostUuid)")
            if !ack.vddActive && !ack.streamReady { sawWaitAck = true }
            if ack.vddActive && ack.streamReady { sawReadyAck = true }
        case .vddLost(let reason):
            print("[SMOKE] VDD_LOST reason=\(reason)")
            sawVddLost = true
            done.signal()
        case .timeout(let ms):
            print("[SMOKE] TIMEOUT \(ms)ms")
            done.signal()
        }
    }
    guard client.start(host: host, port: port, sessionId: "cross-smoke-1", wantStream: true) else {
        print("[SMOKE] FAIL start")
        exit(3)
    }
    _ = done.wait(timeout: .now() + 8.0)
    client.sendByeAndStop()
    let pass = sawWaitAck && sawReadyAck && sawVddLost
    print("[SMOKE] RESULT host=\(host) waitAck=\(sawWaitAck) readyAck=\(sawReadyAck) vddLost=\(sawVddLost) pass=\(pass)")
    exit(pass ? 0 : 4)
}

// MARK: - Unit Test Suite

print("=== SideSpanCoreTests (v\(SideSpanVersion.current())) ===")

// 1. ScopeNormalizerTests
print("[1] ScopeNormalizerTests")
expect(ScopeNormalizer.normalizeHostAddress("fe80::93da:d860:8c52:19ba%21", localInterface: "en7") == "fe80::93da:d860:8c52:19ba%en7", "replace Windows %21 with %en7")
expect(ScopeNormalizer.normalizeHostAddress("fe80::93da:d860:8c52:19ba", localInterface: "en7") == "fe80::93da:d860:8c52:19ba%en7", "append missing %en7 on fe80::")
expect(ScopeNormalizer.normalizeHostAddress("192.168.88.1", localInterface: "en7") == "192.168.88.1", "leave IPv4 unchanged")
expect(ScopeNormalizer.formatURLHost("fe80::93da:d860:8c52:19ba%21", localInterface: "en7") == "[fe80::93da:d860:8c52:19ba%25en7]", "RFC 6874 URL encoding")
expect(ScopeNormalizer.normalizeRTSPURL("rtspenc://[fe80::93da:d860:8c52:19ba%21]:48010", localInterface: "en7") == "rtspenc://[fe80::93da:d860:8c52:19ba%en7]:48010", "normalize rtspSessionUrl %21 -> %en7")

// 2. HeartbeatContractTests
print("[2] HeartbeatContractTests")
let hbJson = HeartbeatCodec.encodeHeartbeat(seq: 5, sessionId: "abc", wantStream: true)
expect(hbJson.contains("\"type\":\"hb\"") && hbJson.contains("\"seq\":5") && hbJson.contains("\"wantStream\":true") && hbJson.hasSuffix("\n"), "encodeHeartbeat matches PLAN007 contract")
expect(HeartbeatCodec.encodeBye(sessionId: "abc").contains("\"type\":\"bye\""), "encodeBye")
expect(HeartbeatCodec.encodeSleep(sessionId: "abc").contains("\"type\":\"sleep\""), "encodeSleep")
if case let .ack(ack) = HeartbeatCodec.decodeServerMessage("{\"type\":\"ack\",\"seq\":9,\"vddActive\":true,\"streamReady\":false,\"sunshinePort\":48989,\"httpsPort\":48984,\"hostUuid\":\"U1\",\"state\":\"activatingdisplay\"}\n") {
    expect(ack.seq == 9 && ack.vddActive && !ack.streamReady && ack.sunshinePort == 48989 && ack.hostUuid == "U1", "decode ack payload")
} else {
    expect(false, "decode ack payload")
}
if case let .vddLost(reason) = HeartbeatCodec.decodeServerMessage("{\"type\":\"vdd_lost\",\"reason\":\"sunshine_exited\"}\n") {
    expect(reason == "sunshine_exited", "decode vdd_lost payload")
} else {
    expect(false, "decode vdd_lost payload")
}
runLoopbackUdpRoundTrip(isIPv6: false, name: "IPv4 loopback UDP")
runLoopbackUdpRoundTrip(isIPv6: true, name: "IPv6 loopback UDP")

// 3. SessionCoordinatorP0GateTests
print("[3] SessionCoordinatorP0GateTests")
do {
    let pairing = MockPairingClient()
    let hb = MockHeartbeatTransport()
    let display = MockVideoDisplay()
    var startedRtsp: String?
    var stopCalls = 0
    let coord = SessionCoordinator(
        pairing: pairing, heartbeat: hb, display: display,
        onStartStream: { rtsp, _, _ in startedRtsp = rtsp; return true },
        onStopStream: { stopCalls += 1 }
    )
    let cfg = SessionConnectConfig(hostAddress: "fe80::93da:d860:8c52:19ba%21", localInterface: "en7", expectedHostUuid: "HOST-UUID-1")
    expect(coord.connect(config: cfg), "coordinator connect")
    expect(hb.startedHost == "fe80::93da:d860:8c52:19ba%en7", "coordinator normalized host scope")

    // Gate must HOLD /launch while vddActive=false or streamReady=false
    hb.onEvent?(.ack(HeartbeatAck(seq: 1, vddActive: false, streamReady: false, sunshinePort: 48989, httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "activatingdisplay")))
    hb.onEvent?(.ack(HeartbeatAck(seq: 2, vddActive: true, streamReady: false, sunshinePort: 48989, httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "activatingdisplay")))
    Thread.sleep(forTimeInterval: 0.08)
    expect(pairing.launchCalls == 0, "P0 gate blocks /launch when streamReady=false")

    // Once BOTH true, /launch proceeds and rtspSessionUrl %21 -> %en7
    hb.onEvent?(.ack(HeartbeatAck(seq: 3, vddActive: true, streamReady: true, sunshinePort: 48989, httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "streaming")))
    expect(waitUntil(1500) { coord.state == .streaming }, "enters streaming after vddActive+streamReady")
    expect(pairing.launchCalls == 1, "exactly 1 /launch call")
    expect(pairing.lastLaunchedAppId == "881448767", "auto-resolved Desktop appId decoupled from hostUuid")
    expect(startedRtsp == "rtspenc://[fe80::93da:d860:8c52:19ba%en7]:48010", "rtspSessionUrl zone normalized")

    // PinningSessionDelegate strict ServerTrustPolicy fail-closed checks (B2)
    expect(!PinningSessionDelegate.shouldTrustLeafDER(policy: .pinnedDER(Data([1, 2, 3])), actualDER: nil), "pinning fail-closed when leaf missing")
    expect(!PinningSessionDelegate.shouldTrustLeafDER(policy: .pinnedDER(Data([1, 2, 3])), actualDER: Data()), "pinning fail-closed when leaf empty")
    expect(!PinningSessionDelegate.shouldTrustLeafDER(policy: .pinnedDER(Data([1, 2, 3])), actualDER: Data([4, 5, 6])), "pinning fail-closed when leaf mismatched")
    expect(!PinningSessionDelegate.shouldTrustLeafDER(policy: .pinnedDER(Data()), actualDER: Data([1, 2, 3])), "pinning fail-closed when expected DER empty")
    expect(PinningSessionDelegate.shouldTrustLeafDER(policy: .pinnedDER(Data([1, 2, 3])), actualDER: Data([1, 2, 3])), "pinning allows exact match")
    expect(PinningSessionDelegate.shouldTrustLeafDER(policy: .initialPairingTOFU, actualDER: nil), "explicit TOFU policy permits initial pairing handshake")
    do {
        _ = try PinningSessionDelegate.requirePinnedPolicy(fromPEM: Data("not-valid-base64!!!".utf8))
        expect(false, "corrupt PEM must throw corruptPinnedCertificate")
    } catch PairError.corruptPinnedCertificate {
        expect(true, "corrupt PEM throws corruptPinnedCertificate (fail-closed)")
    } catch {
        expect(false, "unexpected error for corrupt PEM", "\(error)")
    }
    do {
        _ = try PinningSessionDelegate.requirePinnedPolicy(fromPEM: Data("-----BEGIN CERTIFICATE-----\n-----END CERTIFICATE-----\n".utf8))
        expect(false, "empty PEM must throw corruptPinnedCertificate")
    } catch PairError.corruptPinnedCertificate {
        expect(true, "empty PEM throws corruptPinnedCertificate (fail-closed)")
    } catch {
        expect(false, "unexpected error for empty PEM", "\(error)")
    }
    do {
        let validPolicy = try PinningSessionDelegate.requirePinnedPolicy(fromPEM: Data("-----BEGIN CERTIFICATE-----\nAQID\n-----END CERTIFICATE-----\n".utf8))
        expect(validPolicy == .pinnedDER(Data([1, 2, 3])), "valid PEM parses to pinnedDER")
    } catch {
        expect(false, "valid PEM failed to parse", "\(error)")
    }

    // vdd_lost("display_gone") clears display & stops stream immediately
    hb.onEvent?(.vddLost(reason: "display_gone"))
    expect(stopCalls == 1 && display.clearCalls.last == "vdd_lost:display_gone", "vdd_lost(display_gone) clears display immediately")

    // willSleep sends sleep & clears display
    coord.handleSystemWillSleep()
    expect(hb.sentSleep == 1 && coord.state == .sleeping, "willSleep sends sleep and enters sleeping")
}
do {
    let pairing = MockPairingClient()
    let hb = MockHeartbeatTransport()
    let display = MockVideoDisplay()
    let coord = SessionCoordinator(pairing: pairing, heartbeat: hb, display: display, onStartStream: { _, _, _ in true }, onStopStream: {})
    coord.connect(config: SessionConnectConfig(hostAddress: "192.168.88.1", localInterface: "en7", expectedHostUuid: "HOST-UUID-1"))
    hb.onEvent?(.ack(HeartbeatAck(seq: 1, vddActive: true, streamReady: true, sunshinePort: 48989, httpsPort: 48984, hostUuid: "EVIL-OTHER-UUID", state: "streaming")))
    expect(waitUntil(1000) { coord.state == .faulted }, "host UUID mismatch faults before /launch")
    expect(pairing.launchCalls == 0, "no /launch on UUID mismatch")
    expect(hb.sentBye == 1, "host UUID mismatch stops heartbeat")
}
do {
    let pairing = MockPairingClient()
    let hb = MockHeartbeatTransport()
    let display = MockVideoDisplay()
    let coord = SessionCoordinator(pairing: pairing, heartbeat: hb, display: display, onStartStream: { _, _, _ in false }, onStopStream: {})
    coord.connect(config: SessionConnectConfig(hostAddress: "192.168.88.1", localInterface: "en7", expectedHostUuid: "HOST-UUID-1"))
    hb.onEvent?(.ack(HeartbeatAck(seq: 1, vddActive: true, streamReady: true, sunshinePort: 48989, httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "streaming")))
    expect(waitUntil(1000) { coord.state == .faulted }, "stream_start_failed transitions to faulted")
    expect(hb.sentBye == 1, "stream_start_failed stops heartbeat to prevent 1Hz retry storm")
    hb.onEvent?(.ack(HeartbeatAck(seq: 2, vddActive: true, streamReady: true, sunshinePort: 48989, httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "streaming")))
    Thread.sleep(forTimeInterval: 0.05)
    expect(pairing.launchCalls == 1, "no repeated /launch after stream_start_failed")
}
do {
    let pairing = MockPairingClient()
    let hb = MockHeartbeatTransport()
    let display = MockVideoDisplay()
    var stops = 0
    let coord = SessionCoordinator(pairing: pairing, heartbeat: hb, display: display, onStartStream: { _, _, _ in true }, onStopStream: { stops += 1 })
    coord.autoReconnectEnabled = true
    coord.connect(config: SessionConnectConfig(hostAddress: "192.168.88.1", localInterface: "en7", expectedHostUuid: "HOST-UUID-1"))
    hb.onEvent?(.ack(HeartbeatAck(seq: 1, vddActive: true, streamReady: true, sunshinePort: 48989, httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "streaming")))
    expect(waitUntil(1000) { coord.state == .streaming }, "streaming before manual_restore")
    hb.onEvent?(.vddLost(reason: "manual_restore"))
    expect(coord.state == .idle && hb.stopped == 1 && stops == 1, "vdd_lost(manual_restore) enters idle and stops heartbeat without rebound")
    hb.onEvent?(.ack(HeartbeatAck(seq: 2, vddActive: true, streamReady: true, sunshinePort: 48989, httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "waitingformac")))
    Thread.sleep(forTimeInterval: 0.05)
    expect(pairing.launchCalls == 1 && coord.state == .idle, "manual_restore blocks auto-relaunch on stale ack")

    // host_stopping also enters idle with heartbeat stopped
    coord.connect(config: SessionConnectConfig(hostAddress: "192.168.88.1", localInterface: "en7", expectedHostUuid: "HOST-UUID-1"))
    hb.onEvent?(.vddLost(reason: "host_stopping"))
    expect(coord.state == .idle && hb.stopped == 2, "vdd_lost(host_stopping) enters idle and stops heartbeat")
}

// 4. AnnexBParserTests
print("[4] AnnexBParserTests")
let annexB = Data([0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0x00, 0x00, 0x01, 0x68, 0xCE, 0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x99])
let nalus = AnnexBParser.splitNALUs(annexB)
expect(nalus.count == 3, "split 3 mixed 3/4-byte start code NALUs")
expect(nalus[0] == Data([0x67, 0x42]) && nalus[1] == Data([0x68, 0xCE]) && nalus[2] == Data([0x65, 0x88, 0x99]), "exact NALU payloads")
let packed = AnnexBParser.packLengthPrefixedAVCC(nalus)
expect(packed.prefix(4) == Data([0, 0, 0, 2]) && packed.count == (4 + 2) + (4 + 2) + (4 + 3), "4-byte BE AVCC packing")

// 5. LogRedactorTests (B1 aligned with Windows)
print("[5] LogRedactorTests")
let dirty = """
Connected to 192.168.88.1:48989 mode=2560x1600@60fps
Authorization: Basic c2VjcmV0
Authorization: Bearer eyJhbGciOi.tokSecret
{"password":"MyPassword1","pass":"passVal","pin":"1234","riKey":"rkHex01","aesKey":"akHex02","salt":"saltHex","clientSecret":"csHex","clientSignature":"csig","serverSignature":"ssig","secret":"sec\\"quoted","token":"tokVal","authorization":"authVal","pairing_id":"pair99"}
GET /launch?pin=4829&salt=abcd&mode=2560x1600
pin="7788" password='abc 123' riKey=deadbeef0123
-----BEGIN RSA PRIVATE KEY-----
MIIEvQIBADAN
-----END RSA PRIVATE KEY-----
-----BEGIN CERTIFICATE-----
MIIDXTCCAkW
-----END CERTIFICATE-----
"""
let clean = LogRedactor.redact(dirty)
expect(clean.contains("192.168.88.1:48989") && clean.contains("2560x1600@60fps") && clean.contains("mode=2560x1600"), "preserves normal telemetry fields")
let leaked = ["c2VjcmV0", "eyJhbGciOi.tokSecret", "MyPassword1", "passVal", "1234", "rkHex01", "akHex02", "saltHex", "csHex", "csig", "ssig", "quoted", "tokVal", "authVal", "pair99", "4829", "abcd", "7788", "abc 123", "deadbeef0123", "MIIEvQIBADAN", "MIIDXTCCAkW"].filter { clean.contains($0) }
expect(leaked.isEmpty, "redacts all auth/JSON/quoted/unquoted/PEM secrets", "leaked: \(leaked)")
expect(clean.contains("[REDACTED]") && clean.contains("[REDACTED_PEM_BLOCK]"), "redaction placeholders present")

// 6. CryptoAndIdentityTests
print("[6] CryptoAndIdentityTests")
do {
    let gen = try CryptoIdentityHelper.generateIdentity()
    expect(gen.identity.uniqueId.count == 16, "16-hex uniqueId")
    expect(gen.identity.certPEM.count > 200 && gen.identity.keyPEM.count > 200, "RSA-2048 cert+key PEM generated")
    expect(gen.p12Data.count > 500, "3DES+SHA-1 PKCS#12 generated in memory")
    expect(CryptoIdentityHelper.sha256Hex(of: gen.identity.certPEM).count == 64, "SHA-256 fingerprint hex")
    let tmpKc = "/tmp/ss-unit-\(UUID().uuidString).keychain-db"
    var rawId: UnsafeMutableRawPointer?
    var rawKc: UnsafeMutableRawPointer?
    let impRc = gen.p12Data.withUnsafeBytes { buf in
        ss_import_p12_ephemeral(buf.bindMemory(to: UInt8.self).baseAddress, gen.p12Data.count, CryptoIdentityHelper.ephemeralP12Pass, tmpKc, &rawId, &rawKc)
    }
    expect(impRc == 0 && rawId != nil && rawKc != nil, "ephemeral keychain PKCS#12 import returns SecIdentity")
    if let p = rawId { _ = Unmanaged<SecIdentity>.fromOpaque(p).takeRetainedValue() }
    ss_cleanup_temp_keychain(rawKc, tmpKc)
} catch {
    expect(false, "CryptoIdentityHelper.generateIdentity()", "\(error)")
}

// 7. VersionAndNetworkSmokeTests (C1 single source of truth)
print("[7] VersionAndNetworkSmokeTests")
let expectedVersion: String = {
    if let envPath = ProcessInfo.processInfo.environment["SIDESPAN_VERSION_FILE"],
       let raw = try? String(contentsOfFile: envPath, encoding: .utf8) {
        return raw.trimmingCharacters(in: .whitespacesAndNewlines)
    }
    let relPath = URL(fileURLWithPath: FileManager.default.currentDirectoryPath).appendingPathComponent("../../VERSION").path
    if let raw = try? String(contentsOfFile: relPath, encoding: .utf8) {
        return raw.trimmingCharacters(in: .whitespacesAndNewlines)
    }
    return ""
}()
expect(!expectedVersion.isEmpty && SideSpanVersion.current() == expectedVersion, "reads single-source-of-truth VERSION dynamically", "expected=\(expectedVersion) got=\(SideSpanVersion.current())")
let browser = NWBrowser(for: .bonjour(type: "_sidespan._udp", domain: "local."), using: NWParameters())
browser.cancel()
expect(true, "Network.NWBrowser available on macOS 13 CLT")

// 8. UpdateCheckerAndNegotiationTests
print("[8] UpdateCheckerAndNegotiationTests")
let hb11 = HeartbeatCodec.encodeHeartbeat(seq: 3, sessionId: "s1", wantStream: true, width: 1920, height: 1200, fps: 90)
expect(hb11.contains("\"width\":1920") && hb11.contains("\"height\":1200") && hb11.contains("\"fps\":90"), "encodeHeartbeat includes optional mode")
let hbLegacy = HeartbeatCodec.encodeHeartbeat(seq: 4, sessionId: "s1", wantStream: true)
expect(!hbLegacy.contains("\"width\""), "encodeHeartbeat omits width/height/fps when nil")

if case .ack(let ack11)? = HeartbeatCodec.decodeServerMessage("{\"type\":\"ack\",\"seq\":5,\"vddActive\":true,\"streamReady\":true,\"sunshinePort\":48989,\"httpsPort\":48984,\"hostUuid\":\"U\",\"state\":\"streaming\",\"activeWidth\":1920,\"activeHeight\":1200,\"activeFps\":60}") {
    expect(ack11.activeWidth == 1920 && ack11.activeHeight == 1200 && ack11.activeFps == 60, "decode ack parses activeWidth/Height/Fps")
} else {
    expect(false, "decode ack parses activeWidth/Height/Fps")
}

do {
    let pairing = MockPairingClient()
    let hb = MockHeartbeatTransport()
    let display = MockVideoDisplay()
    var startedMode: String?
    let coord = SessionCoordinator(pairing: pairing, heartbeat: hb, display: display, onStartStream: { _, _, cfg in
        startedMode = cfg.mode
        return true
    }, onStopStream: {})
    coord.connect(config: SessionConnectConfig(hostAddress: "192.168.88.1", localInterface: "en7", expectedHostUuid: "HOST-UUID-1", mode: "2880x1800x120", width: 2880, height: 1800, fps: 120, bitrateKbps: 80000))
    expect(hb.startedWidth == 2880 && hb.startedHeight == 1800 && hb.startedFps == 120, "coordinator forwards requested mode to heartbeat")
    hb.onEvent?(.ack(HeartbeatAck(seq: 1, vddActive: true, streamReady: true, sunshinePort: 48989, httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "streaming", activeWidth: 2560, activeHeight: 1600, activeFps: 60)))
    expect(waitUntil(1000) { coord.state == .streaming }, "coordinator completes fallback launch")
    expect(pairing.lastLaunchedMode == "2560x1600x60" && startedMode == "2560x1600x60", "coordinator adopts negotiated active mode from ack")
}

expect(UpdateChecker.compareVersions("v1.0.0", "v1.1.0") < 0, "SemVer v1.0.0 < v1.1.0")
expect(UpdateChecker.compareVersions("1.1.0", "v1.1.0") == 0, "SemVer 1.1.0 == v1.1.0")
expect(UpdateChecker.compareVersions("v1.1.0-beta.1", "v1.1.0") < 0, "SemVer prerelease < release")
expect(UpdateChecker.isAllowedReleaseUrl("https://github.com/aritob/SideSpan/releases/tag/v1.1.0"), "allows official GitHub release URL")
expect(!UpdateChecker.isAllowedReleaseUrl("https://evil.example/github.com/aritob/SideSpan/releases/tag/v1.1.0"), "blocks spoofed release URL")
let newerData = "{\"tag_name\":\"v1.2.0\",\"html_url\":\"https://github.com/aritob/SideSpan/releases/tag/v1.2.0\",\"body\":\"notes\"}".data(using: .utf8)!
expect(UpdateChecker.parseLatestReleaseJSON(currentVersion: "1.1.0", data: newerData).status == .updateAvailable, "detects newer release")
let evilData = "{\"tag_name\":\"v9.9.9\",\"html_url\":\"https://evil.example/releases/v9.9.9\",\"body\":\"bad\"}".data(using: .utf8)!
expect(UpdateChecker.parseLatestReleaseJSON(currentVersion: "1.1.0", data: evilData).status == .offlineOrFailed, "rejects non-whitelist URL")

for (a, b) in [("beta.2", "beta.10"), ("1", "alpha"), ("alpha", "alpha.1"), ("A", "a")] {
    expect(UpdateChecker.compareVersions("1.2.0-" + a, "1.2.0-" + b) < 0, "SemVer " + a + " < " + b)
}
expect(UpdateChecker.compareVersions("1.bad.2", "1.0.2+test") == 0, "SemVer invalid component stays in position")
do {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
    defer { try? FileManager.default.removeItem(at: root) }
    let url = root.appendingPathComponent("identity")
    let cert = Data([1,2,3])
    let identity = ClientIdentity(uniqueId: "fixture", certPEM: cert, keyPEM: Data(),
        pairedRecords: ["HOST": PairedServerRecord(sunshineUniqueId: "SUN", serverCertPEM: cert, hostName: "Test")])
    try PairingStore(fileFallbackURL: url).saveIdentity(identity)
    let cold = PairingStore(fileFallbackURL: url)
    expect(cold.pairedServerCert(forHostUuid: "host") == cert && cold.pairedServerRecord(forHostUuid: "HOST")?.sunshineUniqueId == "SUN", "Cold identity and independent host IDs")
    try FileManager.default.setAttributes([.posixPermissions: 0o500], ofItemAtPath: root.path)
    defer { try? FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: root.path) }
    do { try cold.resetPairing(); expect(false, "Read-only reset must fail") }
    catch { expect(cold.cachedIdentity?.uniqueId == "fixture", "Failed reset retains cache") }
} catch { expect(false, "Cold pairing fixture \(error)") }

do {
    let hb = MockHeartbeatTransport()
    let coord = SessionCoordinator(pairing: MockPairingClient(), heartbeat: hb, display: MockVideoDisplay(),
        readyTimeout: 0.08, onStartStream: { _,_,_ in false }, onStopStream: {})
    let cfg = SessionConnectConfig(hostAddress: "127.0.0.1", localInterface: "lo0", expectedHostUuid: "HOST")
    coord.connect(config: cfg)
    expect(waitUntil(500) { coord.state == .faulted }, "Host ready deadline")
    coord.connect(config: cfg)
    hb.onEvent?(.timeout(elapsedMs: 8000))
    expect(coord.state == .reconnecting, "Unexpected timeout schedules retry")
    coord.autoReconnectEnabled = false
    expect(coord.state == .idle, "Disable cancels pending retry")
    coord.handleSystemWillSleep()
    coord.resumeAfterWake(restore: false)
    expect(coord.state == .idle, "Wake without restore does not stick in sleeping")
}

do {
    let pairing = MockPairingClient()
    let gate = DispatchSemaphore(value: 0)
    let stopped = DispatchSemaphore(value: 0)
    let hb = MockHeartbeatTransport()
    var starts = 0
    let coord = SessionCoordinator(pairing: pairing, heartbeat: hb, display: MockVideoDisplay(),
        readyTimeout: 0.5, maxReconnectDuration: 1.4, onStartStream: { _,_,_ in starts += 1; _ = gate.wait(timeout: .now() + 2); return true }, onStopStream: { stopped.signal() })
    let cfg = SessionConnectConfig(hostAddress: "127.0.0.1", localInterface: "lo0", expectedHostUuid: "HOST-UUID-1")
    coord.connect(config: cfg)
    hb.onEvent?(.timeout(elapsedMs: 8000))
    expect(waitUntil(1300) { coord.state == .waitingForHostDisplay }, "Retry before hard limit")
    hb.onEvent?(.ack(HeartbeatAck(seq: 1, vddActive: true, streamReady: true, sunshinePort: 48989, httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "streaming")))
    expect(waitUntil(300) { starts == 1 }, "Ready ACK started launch")
    expect(waitUntil(700) { coord.state == .faulted }, "Hard deadline survives ready ACK")
    gate.signal()
    expect(stopped.wait(timeout: .now() + 1) == .success && coord.state == .faulted, "Late stream stopped")
}

do {
    let pairing = MockPairingClient()
    pairing.blockLaunch = DispatchSemaphore(value: 0)
    let hb = MockHeartbeatTransport()
    var starts = 0
    let coord = SessionCoordinator(pairing: pairing, heartbeat: hb, display: MockVideoDisplay(),
        readyTimeout: 0.5, maxReconnectDuration: 1.4, onStartStream: { _,_,_ in starts += 1; return true }, onStopStream: {})
    let cfg = SessionConnectConfig(hostAddress: "127.0.0.1", localInterface: "lo0", expectedHostUuid: "HOST-UUID-1")
    coord.connect(config: cfg)
    hb.onEvent?(.timeout(elapsedMs: 8000))
    expect(waitUntil(1300) { coord.state == .waitingForHostDisplay }, "Retry before hard limit")
    hb.onEvent?(.ack(HeartbeatAck(seq: 1, vddActive: true, streamReady: true, sunshinePort: 48989, httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "streaming")))
    expect(waitUntil(300) { pairing.launchCalls == 1 }, "Ready ACK started launch")
    expect(waitUntil(700) { coord.state == .faulted }, "Hard deadline survives ready ACK")
    pairing.blockLaunch?.signal()
    expect(pairing.cancelledRemote.wait(timeout: .now() + 1) == .success && starts == 0, "Late launch discarded")
}

do {
    let pairing = MockPairingClient()
    pairing.blockLaunch = DispatchSemaphore(value: 0)
    let hb = MockHeartbeatTransport()
    var starts = 0
    let coord = SessionCoordinator(pairing: pairing, heartbeat: hb, display: MockVideoDisplay(),
        onStartStream: { _,_,_ in starts += 1; return true }, onStopStream: {})
    let cfg = SessionConnectConfig(hostAddress: "127.0.0.1", localInterface: "lo0", expectedHostUuid: "HOST-UUID-1")
    coord.connect(config: cfg)
    hb.onEvent?(.ack(HeartbeatAck(seq: 1, vddActive: true, streamReady: true, sunshinePort: 48989, httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "streaming")))
    expect(waitUntil(800) { pairing.launchCalls == 1 }, "Launch in progress before cancellation")
    coord.disconnect()
    pairing.blockLaunch?.signal()
    expect(pairing.cancelledRemote.wait(timeout: .now() + 1) == .success && starts == 0 && coord.state == .idle, "Expired launch cancels remote session without stream")
    coord.connect(config: cfg)
    hb.onEvent?(.timeout(elapsedMs: 8000))
    expect(waitUntil(1600) { coord.state == .waitingForHostDisplay }, "Retry opens a new heartbeat after backoff")
    coord.disconnect()
}

do {
    func entry(_ wired: Bool, _ address: String) -> DiscoveredHost {
        DiscoveredHost(serviceName: "test", interfaceName: wired ? "en7" : "en0",
            interfaceType: wired ? "wiredEthernet" : "wifi", isWiredEthernet: wired,
            ipv4: address, ipv6LinkLocal: nil, httpPort: 48989, httpsPort: 48984,
            hbPort: 48995, uuid: "HOST", discoverMs: 0)
    }
    let current = entry(true, "169.254.1.2")
    let wifi = entry(false, "10.0.0.1")
    expect(DiscoveryService.wiredSnapshot([entry(true, "169.254.2.2"), wifi, current]) == [current],
           "Discovery replaces stale addresses and filters Wi-Fi")
    expect(DiscoveryService.wiredSnapshot([wifi]).isEmpty && DiscoveryService.wiredSnapshot([]).isEmpty,
           "Discovery removes unplugged host on next snapshot")
}

do {
    var policy = AutoConnectPolicy()
    policy.suppress("win")
    policy.willSleep()
    let first = policy.didWake()!
    _ = policy.updateHosts([], now: 1)
    _ = policy.updateHosts(["win"], now: 10)
    expect(!policy.allows("win") && !policy.canResume(first, state: .idle), "Idle wake stays quiet")
    _ = policy.finishWake(first)
    policy.observed(["win"])
    _ = policy.updateHosts(["win"], now: 11)
    expect(!policy.allows("win"), "Sleep preserves manual disconnect")
    _ = policy.updateHosts([], now: 12)
    _ = policy.updateHosts(["win"], now: 14)
    expect(!policy.allows("win"), "Short loss preserves suppression")
    _ = policy.updateHosts([], now: 15)
    _ = policy.updateHosts([], now: 18)
    expect(policy.allows("win"), "Awake cable loss releases suppression")
    policy.suppress("win")
    policy.resetSuppression()
    expect(policy.allows("win"), "Auto connect toggle permits immediate evaluation")
    policy.willSleep()
    let second = policy.didWake()!
    expect(policy.canResume(second, state: .sleeping) && !policy.canResume(first, state: .sleeping), "Only current sleeping session can resume")
    expect(!policy.allows("win"), "Discovery frozen during wake")
    _ = policy.finishWake(second)
    expect(policy.allows("win"), "Discovery resumes after stabilization")
}

for arrival in [5.0, 10, 11, 15, 60] {
    for timerFirst in [true, false] {
        var p = AutoConnectPolicy()
        p.suppress("A")
        p.suppress("B")
        p.willSleep()
        p.observed(["B"])
        let token = p.didWake()!
        p.observed(["B"])
        p.observed([])
        if arrival < 8 { p.observed(["A"]) }
        expect(p.finishWake(token), "Fresh stable timer")
        _ = p.updateHosts(["B"], now: 8)
        if arrival > 11 { _ = p.updateHosts([], now: 11) }
        if timerFirst && arrival >= 8 { _ = p.updateHosts([], now: arrival) }
        if arrival >= 8 { p.observed(["A"]) }
        let now = max(8, arrival)
        _ = p.updateHosts(["A"], now: now)
        expect(!p.allows("A") && !p.allows("B") && p.allows("C"), "Slow wake \(arrival) timerFirst=\(timerFirst)")
        p.observed([])
        _ = p.updateHosts([], now: now + 1)
        p.observed(["A"])
        _ = p.updateHosts(["A"], now: now + 3.9)
        expect(!p.allows("A"), "Debounce brief loss")
        p.observed([])
        _ = p.updateHosts([], now: now + 5)
        if timerFirst { _ = p.updateHosts([], now: now + 8) }
        p.observed(["A"])
        _ = p.updateHosts(["A"], now: now + 8)
        expect(p.allows("A") && !p.allows("B"), "Only confirmed host reconnects after real loss")
        p.release("B")
        expect(p.allows("B"), "Manual release clears pending observation")
    }
}

for entry in [ClientState.waitingForHostDisplay, .streaming, .reconnecting, .idle] {
    for action in ["restore", "disable", "cancel", "switch"] {
        var policy = AutoConnectPolicy()
        let hb = MockHeartbeatTransport()
        let coord = SessionCoordinator(pairing: MockPairingClient(), heartbeat: hb, display: MockVideoDisplay(),
            onStartStream: { _,_,_ in true }, onStopStream: {})
        let cfg = SessionConnectConfig(hostAddress: "127.0.0.1", localInterface: "lo0", expectedHostUuid: "HOST-UUID-1")
        if entry != .idle { coord.connect(config: cfg) }
        if entry == .streaming {
            hb.onEvent?(.ack(HeartbeatAck(seq: 1, vddActive: true, streamReady: true, sunshinePort: 48989,
                httpsPort: 48984, hostUuid: "HOST-UUID-1", state: "streaming")))
        }
        if entry == .reconnecting { hb.onEvent?(.timeout(elapsedMs: 8000)) }
        expect(waitUntil(1500) { coord.state == entry }, "Sleep entry \(entry)")
        let before = hb.starts
        var tokens: [UInt64] = []
        for offset in [0.0, 0.5, 1.4] {
            policy.willSleep()
            coord.handleSystemWillSleep()
            tokens.append(policy.didWake()!)
            expect(policy.didWake() == nil, "No duplicate wake job at \(offset)")
        }
        let latest = tokens.last!
        expect(hb.sentSleep == (entry == .idle ? 0 : 1), "One sleep packet \(entry)")
        expect(!policy.finishWake(tokens[0]) && policy.finishWake(latest), "Stable callback isolated")
        if action == "cancel" { coord.disconnect() }
        if action == "disable" { coord.autoReconnectEnabled = false }
        if action == "switch" {
            coord.connect(config: SessionConnectConfig(hostAddress: "127.0.0.2", localInterface: "lo0", expectedHostUuid: "NEW"))
        }
        for token in [tokens[1], latest, tokens[0], latest] {
            if policy.canResume(token, state: coord.state) { coord.resumeAfterWake(restore: coord.autoReconnectEnabled) }
        }
        let restore = entry != .idle && action == "restore"
        let connected = restore || action == "switch"
        expect(coord.state == (connected ? .waitingForHostDisplay : .idle) &&
            hb.starts == before + (connected ? 1 : 0), "Final wake \(entry) \(action)")
        if connected {
            expect(hb.startedHost == (restore ? "127.0.0.1" : "127.0.0.2"), "Correct retained host")
            let prior = hb.sentSleep
            coord.handleSystemWillSleep()
            expect(hb.sentSleep == prior + 1, "New sleep after resume")
        }
        coord.disconnect()
    }
}

for cancel in [2.0, 9.0] {
    for arrival in [15.0, 60.0] {
        for emptySnapshot in [false, true] {
            for hostStop in [false, true] {
                var policy = AutoConnectPolicy()
                let hb = MockHeartbeatTransport()
                let coord = SessionCoordinator(pairing: MockPairingClient(), heartbeat: hb, display: MockVideoDisplay(),
                    onStartStream: { _,_,_ in true }, onStopStream: {})
                let cfg = SessionConnectConfig(hostAddress: "127.0.0.1", localInterface: "lo0", expectedHostUuid: "A")
                coord.connect(config: cfg)
                policy.willSleep()
                coord.handleSystemWillSleep()
                let token = policy.didWake()!
                if policy.canResume(token, state: coord.state) { coord.resumeAfterWake(restore: true) }
                expect(coord.state == .waitingForHostDisplay && hb.starts == 2, "Wake resumes pending session")
                if emptySnapshot { policy.observed([]) }
                if cancel > 8 { _ = policy.finishWake(token) }
                if hostStop {
                    hb.onEvent?(.vddLost(reason: "manual_restore"))
                } else {
                    coord.disconnect()
                }
                policy.suppress("A")
                if cancel < 8 { _ = policy.finishWake(token) }
                var transitions = 0
                coord.onStateChanged = { _,_ in transitions += 1 }
                let check = max(8, cancel)
                _ = policy.updateHosts([], now: check)
                if emptySnapshot { policy.observed([]) }
                _ = policy.updateHosts([], now: check + 3)
                policy.observed(["A"])
                _ = policy.updateHosts(["A"], now: arrival)
                if policy.allows("A") && coord.state == .idle { coord.connect(config: cfg) }
                expect(coord.state == .idle && hb.starts == 2 && transitions == 0 && policy.allows("B"),
                    "Wake cancellation \(cancel) first=\(arrival) empty=\(emptySnapshot) hostStop=\(hostStop)")
                policy.observed([])
                _ = policy.updateHosts([], now: arrival + 1)
                _ = policy.updateHosts([], now: arrival + 4)
                policy.observed(["A"])
                expect(policy.allows("A"), "Confirmed reappearance permits later cable reconnect")
                coord.disconnect()
            }
        }
    }
}

do {
    var p = AutoConnectPolicy()
    p.willSleep()
    let token = p.didWake()!
    p.observed(["A"])
    p.suppress("A")
    _ = p.finishWake(token)
    p.suppress("B")
    p.observed([])
    _ = p.updateHosts([], now: 10)
    _ = p.updateHosts([], now: 13)
    expect(p.allows("A") && !p.allows("B"), "Only previously observed host releases on loss")
    p.resetSuppression()
    expect(p.allows("B"), "Toggle restores eligibility after new wake cancellation")
}

print("=== SUMMARY: passed=\(passedCount) failed=\(failedCount) ===")
exit(failedCount == 0 ? 0 : 1)
