import Foundation

/// Automatically strips secrets (PEM blocks, auth headers, JSON credentials, quoted/unquoted key=value secrets)
/// from diagnostic logs. Rules are aligned with Windows DiagnosticLogger.cs (B1).
public enum LogRedactor {
    private static let jsonSecretKeys = "password|newPassword|confirmNewPassword|currentPassword|pass|pin|riKey|aesKey|salt|clientSecret|clientSignature|serverSignature|cakey|privateKey|private_key|api_key|apiKey|secret|token|authorization|pairing_id"
    private static let kvSecretKeys = "password|newPassword|confirmNewPassword|currentPassword|pass|pin|riKey|aesKey|salt|clientSecret|clientSignature|serverSignature|cakey|privateKey|private_key|api_key|apiKey|secret|token|pairing_id"

    private static let patterns: [(NSRegularExpression, String)] = {
        let specs: [(String, String)] = [
            (#"-----BEGIN [A-Z0-9 ]+-----[\s\S]*?-----END [A-Z0-9 ]+-----"#, "[REDACTED_PEM_BLOCK]"),
            (#"(Authorization\s*:\s*(?:Basic|Bearer)\s+)[^\r\n]+"#, "$1[REDACTED]"),
            ("(\"(?:\(jsonSecretKeys))\"\\s*:\\s*)\"(?:\\\\.|[^\"\\\\])*\"", "$1\"[REDACTED]\""),
            ("\\b((?:\(kvSecretKeys))\\s*[=:]\\s*)\"(?:\\\\.|[^\"\\\\])*\"", "$1\"[REDACTED]\""),
            ("\\b((?:\(kvSecretKeys))\\s*[=:]\\s*)'(?:\\\\.|[^'\\\\])*'", "$1'[REDACTED]'"),
            ("\\b((?:\(kvSecretKeys))\\s*[=:]\\s*)[^\\s&,;\"']+", "$1[REDACTED]")
        ]
        return specs.compactMap { pat, rep in
            guard let rx = try? NSRegularExpression(pattern: pat, options: [.caseInsensitive]) else { return nil }
            return (rx, rep)
        }
    }()

    public static func redact(_ input: String) -> String {
        guard !input.isEmpty else { return "" }
        var result = input
        for (rx, template) in patterns {
            let range = NSRange(result.startIndex..<result.endIndex, in: result)
            result = rx.stringByReplacingMatches(in: result, options: [], range: range, withTemplate: template)
        }
        return result
    }
}

public final class DiagnosticLogger: @unchecked Sendable {
    public enum Level: String {
        case debug = "DEBUG"
        case info = "INFO"
        case warn = "WARN"
        case error = "ERROR"
    }

    private let lock = NSLock()
    private let logFileURL: URL?
    private let maxBytes: Int
    private var ringBuffer: [String] = []
    private let maxLines: Int
    public var onLogLine: ((String) -> Void)?

    public init(logDirectory: URL? = nil, maxBytes: Int = 2 * 1024 * 1024, maxLines: Int = 500) {
        self.maxBytes = max(4096, maxBytes)
        self.maxLines = max(50, maxLines)
        if let dir = logDirectory {
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            self.logFileURL = dir.appendingPathComponent("sidespan-mac.log")
        } else {
            self.logFileURL = nil
        }
    }

    public func debug(_ category: String, _ message: String) { log(.debug, category, message) }
    public func info(_ category: String, _ message: String) { log(.info, category, message) }
    public func warn(_ category: String, _ message: String) { log(.warn, category, message) }
    public func error(_ category: String, _ message: String) { log(.error, category, message) }

    public func log(_ level: Level, _ category: String, _ message: String) {
        let safe = LogRedactor.redact(message)
        let ts = ISO8601DateFormatter().string(from: Date())
        let line = "\(ts) [\(level.rawValue)] [\(category)] \(safe)"

        lock.lock()
        ringBuffer.append(line)
        if ringBuffer.count > maxLines {
            ringBuffer.removeFirst(ringBuffer.count - maxLines)
        }
        if let url = logFileURL {
            appendLocked(line + "\n", to: url)
        }
        let callback = onLogLine
        lock.unlock()

        callback?(line)
    }

    public func exportRedactedText() -> String {
        lock.lock()
        let snapshot = ringBuffer.joined(separator: "\n")
        lock.unlock()
        return LogRedactor.redact(snapshot)
    }

    private func appendLocked(_ text: String, to url: URL) {
        guard let data = text.data(using: .utf8) else { return }
        let fm = FileManager.default
        if let attrs = try? fm.attributesOfItem(atPath: url.path),
           let size = attrs[.size] as? Int,
           size >= maxBytes {
            let rotated = url.appendingPathExtension("1")
            try? fm.removeItem(at: rotated)
            try? fm.moveItem(at: url, to: rotated)
        }
        if fm.fileExists(atPath: url.path), let fh = try? FileHandle(forWritingTo: url) {
            defer { try? fh.close() }
            do {
                try fh.seekToEnd()
                try fh.write(contentsOf: data)
            } catch { return }
        } else {
            try? data.write(to: url, options: [.atomic])
        }
    }
}
