import Foundation

/// Normalizes IPv6 Link-Local zone IDs between Windows (e.g. `%21`) and macOS (e.g. `%en7`),
/// and encodes RFC 6874 host components for HTTP/HTTPS URLs (`[fe80::...%25en7]`).
public enum ScopeNormalizer {
    public static func isIPv6LinkLocal(_ address: String) -> Bool {
        let lower = address.lowercased()
        return lower.hasPrefix("fe80:")
    }

    /// Replaces any existing `%<scope>` (including Windows `%21` or `%2521`) with Mac local `%<localInterface>`.
    /// Leaves IPv4 addresses unchanged.
    public static func normalizeHostAddress(_ address: String, localInterface: String?) -> String {
        let trimmed = address.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed.contains(":") else { return trimmed }

        var bare = trimmed
        if bare.hasPrefix("[") && bare.hasSuffix("]") {
            bare = String(bare.dropFirst().dropLast())
        }
        let decoded = bare.replacingOccurrences(of: "%25", with: "%")
        let ipOnly = decoded.split(separator: "%", maxSplits: 1, omittingEmptySubsequences: false).first.map(String.init) ?? decoded

        if isIPv6LinkLocal(ipOnly), let iface = localInterface, !iface.isEmpty {
            return "\(ipOnly)%\(iface)"
        }
        return decoded
    }

    /// Formats a host literal suitable for embedding in HTTP/HTTPS URLs per RFC 6874.
    public static func formatURLHost(_ address: String, localInterface: String? = nil) -> String {
        let normalized = normalizeHostAddress(address, localInterface: localInterface)
        guard normalized.contains(":") else { return normalized }
        let escaped = normalized.replacingOccurrences(of: "%", with: "%25")
        return "[\(escaped)]"
    }

    /// Normalizes Windows Zone IDs inside Sunshine `rtspSessionUrl` (e.g. `rtspenc://[fe80::...%21]:48010` -> `rtspenc://[fe80::...%en7]:48010`).
    public static func normalizeRTSPURL(_ urlString: String, localInterface: String) -> String {
        guard !localInterface.isEmpty,
              let openIdx = urlString.firstIndex(of: "["),
              let closeIdx = urlString.firstIndex(of: "]"),
              openIdx < closeIdx else {
            return urlString
        }
        let hostStart = urlString.index(after: openIdx)
        let innerHost = String(urlString[hostStart..<closeIdx])
        let fixedHost = normalizeHostAddress(innerHost, localInterface: localInterface)
        var result = urlString
        result.replaceSubrange(hostStart..<closeIdx, with: fixedHost)
        return result
    }
}
