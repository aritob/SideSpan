import Foundation

public enum UpdateCheckStatus: Equatable, Sendable {
    case upToDate
    case updateAvailable
    case offlineOrFailed
}

public struct UpdateCheckResult: Equatable, Sendable {
    public let status: UpdateCheckStatus
    public let currentVersion: String
    public let latestVersion: String?
    public let releaseUrl: String?
    public let releaseNotes: String?
    public let message: String

    public init(status: UpdateCheckStatus,
                currentVersion: String,
                latestVersion: String?,
                releaseUrl: String?,
                releaseNotes: String?,
                message: String) {
        self.status = status
        self.currentVersion = currentVersion
        self.latestVersion = latestVersion
        self.releaseUrl = releaseUrl
        self.releaseNotes = releaseNotes
        self.message = message
    }
}

/// Manual-only GitHub Releases update checker with strict SemVer comparison
/// and URL whitelist enforcement. Never polls in the background.
public enum UpdateChecker {
    public static let latestReleaseApiUrl = "https://api.github.com/repos/aritob/SideSpan/releases/latest"
    public static let allowedReleaseUrlPrefix = "https://github.com/aritob/SideSpan/releases/"

    public static func isAllowedReleaseUrl(_ urlString: String?) -> Bool {
        guard let raw = urlString, !raw.isEmpty,
              let url = URL(string: raw),
              url.scheme?.lowercased() == "https",
              url.host?.lowercased() == "github.com" else {
            return false
        }
        return raw.lowercased().hasPrefix(allowedReleaseUrlPrefix.lowercased())
    }

    public static func parseSemVer(_ version: String) -> (major: Int, minor: Int, patch: Int, pre: String) {
        var clean = version.trimmingCharacters(in: .whitespacesAndNewlines)
        if clean.hasPrefix("v") || clean.hasPrefix("V") {
            clean.removeFirst()
        }
        if let plusIdx = clean.firstIndex(of: "+") {
            clean = String(clean[..<plusIdx])
        }
        var pre = ""
        if let dashIdx = clean.firstIndex(of: "-") {
            pre = String(clean[clean.index(after: dashIdx)...])
            clean = String(clean[..<dashIdx])
        }
        let parts = clean.split(separator: ".", omittingEmptySubsequences: false).map { part -> Int in
            guard part.utf8.allSatisfy({ (48...57).contains($0) }), let n = Int32(part) else { return 0 }
            return Int(n)
        }
        return (
            major: parts.count > 0 ? parts[0] : 0,
            minor: parts.count > 1 ? parts[1] : 0,
            patch: parts.count > 2 ? parts[2] : 0,
            pre: pre
        )
    }

    public static func compareVersions(_ a: String, _ b: String) -> Int {
        let pa = parseSemVer(a)
        let pb = parseSemVer(b)
        if pa.major != pb.major { return pa.major < pb.major ? -1 : 1 }
        if pa.minor != pb.minor { return pa.minor < pb.minor ? -1 : 1 }
        if pa.patch != pb.patch { return pa.patch < pb.patch ? -1 : 1 }
        if pa.pre.isEmpty && !pb.pre.isEmpty { return 1 }
        if !pa.pre.isEmpty && pb.pre.isEmpty { return -1 }
        if pa.pre == pb.pre { return 0 }
        let left = pa.pre.components(separatedBy: ".")
        let right = pb.pre.components(separatedBy: ".")
        for (x, y) in zip(left, right) where x != y {
            let nx = !x.isEmpty && x.utf8.allSatisfy { (48...57).contains($0) }
            let ny = !y.isEmpty && y.utf8.allSatisfy { (48...57).contains($0) }
            if nx != ny { return nx ? -1 : 1 }
            if nx && x.count != y.count { return x.count < y.count ? -1 : 1 }
            return x.utf8.lexicographicallyPrecedes(y.utf8) ? -1 : 1
        }
        return left.count < right.count ? -1 : 1
    }

    public static func parseLatestReleaseJSON(currentVersion: String, data: Data) -> UpdateCheckResult {
        guard let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else {
            return UpdateCheckResult(
                status: .offlineOrFailed,
                currentVersion: currentVersion,
                latestVersion: nil,
                releaseUrl: nil,
                releaseNotes: nil,
                message: "更新响应格式异常，请稍后重试。"
            )
        }
        let tag = (obj["tag_name"] as? String) ?? ""
        let htmlUrl = (obj["html_url"] as? String) ?? ""
        let body = (obj["body"] as? String) ?? ""

        guard !tag.isEmpty else {
            return UpdateCheckResult(
                status: .offlineOrFailed,
                currentVersion: currentVersion,
                latestVersion: nil,
                releaseUrl: nil,
                releaseNotes: nil,
                message: "无法解析最新版本号，请稍后重试。"
            )
        }

        guard isAllowedReleaseUrl(htmlUrl) else {
            return UpdateCheckResult(
                status: .offlineOrFailed,
                currentVersion: currentVersion,
                latestVersion: tag,
                releaseUrl: nil,
                releaseNotes: nil,
                message: "返回的发布页链接未通过安全白名单校验，已拦截。"
            )
        }

        let normLatest = (tag.hasPrefix("v") || tag.hasPrefix("V")) ? tag : "v\(tag)"
        let normCurrent = (currentVersion.hasPrefix("v") || currentVersion.hasPrefix("V")) ? currentVersion : "v\(currentVersion)"

        if compareVersions(tag, currentVersion) > 0 {
            let summary = body.count > 600 ? String(body.prefix(600)) + "…" : body
            return UpdateCheckResult(
                status: .updateAvailable,
                currentVersion: normCurrent,
                latestVersion: normLatest,
                releaseUrl: htmlUrl,
                releaseNotes: summary,
                message: "发现新版本 \(normLatest)（当前 \(normCurrent)）。"
            )
        }

        return UpdateCheckResult(
            status: .upToDate,
            currentVersion: normCurrent,
            latestVersion: normLatest,
            releaseUrl: htmlUrl,
            releaseNotes: nil,
            message: "当前已是最新版本（\(normCurrent)）。"
        )
    }

    public static func checkLatest(currentVersion: String) async -> UpdateCheckResult {
        guard let url = URL(string: latestReleaseApiUrl) else {
            return UpdateCheckResult(status: .offlineOrFailed, currentVersion: currentVersion, latestVersion: nil, releaseUrl: nil, releaseNotes: nil, message: "无效的更新地址。")
        }
        var req = URLRequest(url: url, timeoutInterval: 8.0)
        req.setValue("SideSpan/\(currentVersion.trimmingCharacters(in: CharacterSet(charactersIn: "vV")))", forHTTPHeaderField: "User-Agent")
        req.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")

        do {
            let (data, resp) = try await URLSession.shared.data(for: req)
            if let http = resp as? HTTPURLResponse, !(200...299).contains(http.statusCode) {
                let msg = http.statusCode == 403
                    ? "GitHub API 访问受限，请稍后再试或手动访问发布页。"
                    : "检查更新失败（HTTP \(http.statusCode)），请稍后重试。"
                return UpdateCheckResult(status: .offlineOrFailed, currentVersion: currentVersion, latestVersion: nil, releaseUrl: nil, releaseNotes: nil, message: msg)
            }
            return parseLatestReleaseJSON(currentVersion: currentVersion, data: data)
        } catch {
            return UpdateCheckResult(
                status: .offlineOrFailed,
                currentVersion: currentVersion,
                latestVersion: nil,
                releaseUrl: nil,
                releaseNotes: nil,
                message: "当前无法连接 GitHub 检查更新，请确认外网连接或稍后再试。"
            )
        }
    }
}
