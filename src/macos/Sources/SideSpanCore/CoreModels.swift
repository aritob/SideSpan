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
        return "1.1.0"
    }
}

public enum ResolutionPreset: String, CaseIterable, Codable, Sendable {
    case auto = "auto"
    case r2560x1600 = "2560x1600"
    case r1920x1200 = "1920x1200"
    case r2880x1800 = "2880x1800"
    case r2560x1440 = "2560x1440"
    case r1920x1080 = "1920x1080"

    public var displayName: String {
        switch self {
        case .auto: return "自动匹配本机屏幕（推荐）"
        case .r2560x1600: return "2560×1600（16:10）"
        case .r1920x1200: return "1920×1200（16:10）"
        case .r2880x1800: return "2880×1800（16:10）"
        case .r2560x1440: return "2560×1440（16:9）"
        case .r1920x1080: return "1920×1080（16:9）"
        }
    }

    public func resolveSize(screenPixels: (width: Int, height: Int)? = nil) -> (width: Int, height: Int) {
        switch self {
        case .auto:
            if let px = screenPixels, px.width >= 1280, px.height >= 720 {
                let evenW = px.width - (px.width % 2)
                let evenH = px.height - (px.height % 2)
                return (evenW, evenH)
            }
            return (2560, 1600)
        case .r2560x1600: return (2560, 1600)
        case .r1920x1200: return (1920, 1200)
        case .r2880x1800: return (2880, 1800)
        case .r2560x1440: return (2560, 1440)
        case .r1920x1080: return (1920, 1080)
        }
    }
}

public enum FrameRatePreset: Int, CaseIterable, Codable, Sendable {
    case fps60 = 60
    case fps90 = 90
    case fps120 = 120

    public var displayName: String {
        switch self {
        case .fps60: return "60 FPS（推荐）"
        case .fps90: return "90 FPS"
        case .fps120: return "120 FPS"
        }
    }
}

public enum BitratePreset: Int, CaseIterable, Codable, Sendable {
    case mbps20 = 20000
    case mbps30 = 30000
    case mbps50 = 50000
    case mbps80 = 80000
    case mbps100 = 100000
    case mbps150 = 150000

    public var mbps: Int { rawValue / 1000 }

    public var displayName: String {
        switch self {
        case .mbps50: return "50 Mbps（推荐）"
        default: return "\(mbps) Mbps"
        }
    }
}

public enum DisplayModePreset: String, CaseIterable, Codable, Sendable {
    case borderlessFullscreen = "fullscreen"
    case windowed = "windowed"

    public var displayName: String {
        switch self {
        case .borderlessFullscreen: return "无边框全屏（推荐）"
        case .windowed: return "窗口模式"
        }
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
    public let activeWidth: Int?
    public let activeHeight: Int?
    public let activeFps: Int?

    public init(seq: Int64,
                vddActive: Bool,
                streamReady: Bool,
                sunshinePort: Int,
                httpsPort: Int,
                hostUuid: String,
                state: String,
                activeWidth: Int? = nil,
                activeHeight: Int? = nil,
                activeFps: Int? = nil) {
        self.seq = seq
        self.vddActive = vddActive
        self.streamReady = streamReady
        self.sunshinePort = sunshinePort
        self.httpsPort = httpsPort
        self.hostUuid = hostUuid
        self.state = state
        self.activeWidth = activeWidth
        self.activeHeight = activeHeight
        self.activeFps = activeFps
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
