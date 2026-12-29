import Foundation
import SideSpanCore

public struct AppPreferences: Codable {
    public var autoConnect: Bool = true
    public var codecPresetRaw: String = CodecPreset.hevc444.rawValue
    public var manualHost: String = ""
    public var lastPairedHostUuid: String = ""

    public var codecPreset: CodecPreset {
        get { CodecPreset(rawValue: codecPresetRaw) ?? .hevc444 }
        set { codecPresetRaw = newValue.rawValue }
    }

    public init() {}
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
