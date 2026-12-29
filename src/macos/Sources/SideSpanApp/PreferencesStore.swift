import Foundation
import SideSpanCore

public struct AppPreferences: Codable {
    public var autoConnect: Bool = true
    public var codecPresetRaw: String = CodecPreset.hevc444.rawValue
    public var resolutionPresetRaw: String = ResolutionPreset.auto.rawValue
    public var frameRateRaw: Int = FrameRatePreset.fps60.rawValue
    public var bitrateKbps: Int = BitratePreset.mbps50.rawValue
    public var displayModeRaw: String = DisplayModePreset.borderlessFullscreen.rawValue
    public var preventSleepWhileStreaming: Bool = true
    public var manualHost: String = ""
    public var lastPairedHostUuid: String = ""

    public var codecPreset: CodecPreset {
        get { CodecPreset(rawValue: codecPresetRaw) ?? .hevc444 }
        set { codecPresetRaw = newValue.rawValue }
    }

    public var resolutionPreset: ResolutionPreset {
        get { ResolutionPreset(rawValue: resolutionPresetRaw) ?? .auto }
        set { resolutionPresetRaw = newValue.rawValue }
    }

    public var frameRatePreset: FrameRatePreset {
        get { FrameRatePreset(rawValue: frameRateRaw) ?? .fps60 }
        set { frameRateRaw = newValue.rawValue }
    }

    public var bitratePreset: BitratePreset {
        get { BitratePreset(rawValue: bitrateKbps) ?? .mbps50 }
        set { bitrateKbps = newValue.rawValue }
    }

    public var displayModePreset: DisplayModePreset {
        get { DisplayModePreset(rawValue: displayModeRaw) ?? .borderlessFullscreen }
        set { displayModeRaw = newValue.rawValue }
    }

    public init() {}

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.autoConnect = (try? c.decode(Bool.self, forKey: .autoConnect)) ?? true
        self.codecPresetRaw = (try? c.decode(String.self, forKey: .codecPresetRaw)) ?? CodecPreset.hevc444.rawValue
        self.resolutionPresetRaw = (try? c.decode(String.self, forKey: .resolutionPresetRaw)) ?? ResolutionPreset.auto.rawValue
        self.frameRateRaw = (try? c.decode(Int.self, forKey: .frameRateRaw)) ?? FrameRatePreset.fps60.rawValue
        self.bitrateKbps = (try? c.decode(Int.self, forKey: .bitrateKbps)) ?? BitratePreset.mbps50.rawValue
        self.displayModeRaw = (try? c.decode(String.self, forKey: .displayModeRaw)) ?? DisplayModePreset.borderlessFullscreen.rawValue
        self.preventSleepWhileStreaming = (try? c.decode(Bool.self, forKey: .preventSleepWhileStreaming)) ?? true
        self.manualHost = (try? c.decode(String.self, forKey: .manualHost)) ?? ""
        self.lastPairedHostUuid = (try? c.decode(String.self, forKey: .lastPairedHostUuid)) ?? ""
    }
}

/// Persists non-sensitive Mac client preferences only (ZERO private keys, PINs, or certificates).
public final class PreferencesStore {
    private let fileURL: URL
    public private(set) var preferences: AppPreferences

    public init(directory: URL? = nil) {
        let base = directory ?? FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first!
            .appendingPathComponent("SideSpan", isDirectory: true)
        try? FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        self.fileURL = base.appendingPathComponent("preferences.json")
        if let data = try? Data(contentsOf: fileURL),
           let decoded = try? JSONDecoder().decode(AppPreferences.self, from: data) {
            self.preferences = decoded
        } else {
            self.preferences = AppPreferences()
        }
    }

    public func update(_ mutate: (inout AppPreferences) -> Void) {
        mutate(&preferences)
        if let data = try? JSONEncoder().encode(preferences) {
            try? data.write(to: fileURL, options: [.atomic])
        }
    }
}
