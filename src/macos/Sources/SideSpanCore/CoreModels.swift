import Foundation
import CMoonlightBridge

public enum SideSpanVersion {
    /// Reads single-source-of-truth VERSION file (env override supported for build/test runners).
    public static func current() -> String {
        if let envPath = ProcessInfo.processInfo.environment["SIDESPAN_VERSION_FILE"],
           let txt = try? String(contentsOfFile: envPath, encoding: .utf8) {
            let trimmed = txt.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmed.isEmpty { return trimmed }
        }
        if let url = Bundle.main.url(forResource: "VERSION", withExtension: nil),
           let txt = try? String(contentsOf: url, encoding: .utf8) {
            let trimmed = txt.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmed.isEmpty { return trimmed }
        }
        let candidates = [
            "../VERSION",
            "./VERSION",
            FileManager.default.currentDirectoryPath + "/../VERSION"
        ]
        for path in candidates {
            if let txt = try? String(contentsOfFile: path, encoding: .utf8) {
                let trimmed = txt.trimmingCharacters(in: .whitespacesAndNewlines)
                if !trimmed.isEmpty { return trimmed }
            }
        }
        return "1.0.0"
    }
}

public enum CodecPreset: String, CaseIterable, Codable, Sendable {
    case hevc444 = "hevc_444"
    case hevc420 = "hevc_420"
    case h264_420 = "h264_420"

    public var displayName: String {
        switch self {
        case .hevc444: return "HEVC 4:4:4 8-bit（文字最清晰·推荐）"
        case .hevc420: return "HEVC 4:2:0"
        case .h264_420: return "H.264 4:2:0"
        }
    }

    public var supportedVideoFormats: Int32 {
        switch self {
        case .hevc444: return VIDEO_FORMAT_H265_REXT8_444
        case .hevc420: return VIDEO_FORMAT_H265
        case .h264_420: return VIDEO_FORMAT_H264
        }
    }

    public var wants444: Bool { self == .hevc444 }
}

public enum ClientState: String, Sendable {
    case idle
    case discovering
    case pairing
    case waitingForHostDisplay
    case streaming
    case sleeping
    case reconnecting
    case faulted
}

public struct DiscoveredHost: Equatable, Sendable {
    public let serviceName: String
    public let interfaceName: String
    public let interfaceType: String
    public let isWiredEthernet: Bool
    public let ipv4: String?
    public let ipv6LinkLocal: String?
    public let httpPort: Int
    public let httpsPort: Int
    public let hbPort: Int
    public let uuid: String
    public let discoverMs: Double

    public init(serviceName: String,
                interfaceName: String,
                interfaceType: String,
                isWiredEthernet: Bool,
                ipv4: String?,
                ipv6LinkLocal: String?,
                httpPort: Int,
                httpsPort: Int,
                hbPort: Int,
                uuid: String,
                discoverMs: Double) {
        self.serviceName = serviceName
        self.interfaceName = interfaceName
        self.interfaceType = interfaceType
        self.isWiredEthernet = isWiredEthernet
        self.ipv4 = ipv4
        self.ipv6LinkLocal = ipv6LinkLocal
        self.httpPort = httpPort
        self.httpsPort = httpsPort
        self.hbPort = hbPort
        self.uuid = uuid
        self.discoverMs = discoverMs
    }

    /// Preferred host address: IPv6 Link-Local (Decision Gate D primary) with IPv4 fallback.
    public var preferredAddress: String? {
        return ipv6LinkLocal ?? ipv4
    }
}

public struct HeartbeatAck: Equatable, Sendable {
    public let seq: Int64
    public let vddActive: Bool
    public let streamReady: Bool
    public let sunshinePort: Int
    public let httpsPort: Int
    public let hostUuid: String
    public let state: String

    public init(seq: Int64,
                vddActive: Bool,
                streamReady: Bool,
                sunshinePort: Int,
                httpsPort: Int,
                hostUuid: String,
                state: String) {
        self.seq = seq
        self.vddActive = vddActive
        self.streamReady = streamReady
        self.sunshinePort = sunshinePort
        self.httpsPort = httpsPort
        self.hostUuid = hostUuid
        self.state = state
    }
}

public enum HeartbeatEvent: Equatable, Sendable {
    case ack(HeartbeatAck)
    case vddLost(reason: String)
    case timeout(elapsedMs: Int)
}

public struct StreamStats: Equatable, Sendable {
    public let fps: Double
    public let enqueueMs: Double
    public let netAssembleMs: Double
    public let hostEncodeMs: Double
    public let rttMs: UInt32
    public let rttVarianceMs: UInt32
    public let droppedFrames: Int
    public let codecName: String
    public let width: Int
    public let height: Int

    public init(fps: Double,
                enqueueMs: Double,
                netAssembleMs: Double,
                hostEncodeMs: Double,
                rttMs: UInt32,
                rttVarianceMs: UInt32,
                droppedFrames: Int,
                codecName: String,
                width: Int,
                height: Int) {
        self.fps = fps
        self.enqueueMs = enqueueMs
        self.netAssembleMs = netAssembleMs
        self.hostEncodeMs = hostEncodeMs
        self.rttMs = rttMs
        self.rttVarianceMs = rttVarianceMs
        self.droppedFrames = droppedFrames
        self.codecName = codecName
        self.width = width
        self.height = height
    }
}

public enum SessionError: LocalizedError, Equatable {
    case hostUuidMismatch(expected: String, actual: String)
    case serverCertificateMismatch
    case invalidAddress(String)
    case heartbeatFailed(String)

    public var errorDescription: String? {
        switch self {
        case .hostUuidMismatch(let exp, let act):
            return "Host UUID mismatch (expected \(exp), got \(act))"
        case .serverCertificateMismatch:
            return "Host certificate fingerprint does not match paired identity"
        case .invalidAddress(let addr):
            return "Invalid host address: \(addr)"
        case .heartbeatFailed(let msg):
            return "Heartbeat error: \(msg)"
        }
    }
}
