using System.Net.Http.Headers;
using System.Text.Json;

namespace SideSpan.Core.Update;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    OfflineOrFailed
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseUrl,
    string? ReleaseNotes,
    string Message);

/// <summary>
/// Manual-only GitHub Releases update checker with strict SemVer comparison
/// and URL whitelist enforcement. Never performs background polling.
/// </summary>
public static class UpdateChecker
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/aritob/SideSpan/releases/latest";
    public const string AllowedReleaseUrlPrefix = "https://github.com/aritob/SideSpan/releases/";

    public static bool IsAllowedReleaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        return url.StartsWith(AllowedReleaseUrlPrefix, StringComparison.OrdinalIgnoreCase) &&
               Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase);
    }

    public static int CompareVersions(string a, string b)
    {
        var pa = ParseSemVer(a);
        var pb = ParseSemVer(b);
        if (pa.Major != pb.Major) return pa.Major.CompareTo(pb.Major);
        if (pa.Minor != pb.Minor) return pa.Minor.CompareTo(pb.Minor);
        if (pa.Patch != pb.Patch) return pa.Patch.CompareTo(pb.Patch);

        bool aPre = !string.IsNullOrEmpty(pa.PreRelease);
        bool bPre = !string.IsNullOrEmpty(pb.PreRelease);
        if (!aPre && bPre) return 1;
        if (aPre && !bPre) return -1;
        var left = pa.PreRelease.Split('.');
        var right = pb.PreRelease.Split('.');
        foreach (var (x, y) in left.Zip(right))
        {
            if (x == y) continue;
            bool nx = x.Length > 0 && x.All(char.IsAsciiDigit);
            bool ny = y.Length > 0 && y.All(char.IsAsciiDigit);
            if (nx != ny) return nx ? -1 : 1;
            if (nx && x.Length != y.Length) return x.Length.CompareTo(y.Length);
            return string.CompareOrdinal(x, y);
        }
        return left.Length.CompareTo(right.Length);
    }

    public static (int Major, int Minor, int Patch, string PreRelease) ParseSemVer(string version)
    {
        string clean = (version ?? "").Trim();
        if (clean.StartsWith('v') || clean.StartsWith('V'))
            clean = clean[1..];
        int buildIdx = clean.IndexOf('+');
        if (buildIdx >= 0) clean = clean[..buildIdx];

        string pre = "";
        int dashIdx = clean.IndexOf('-');
        if (dashIdx >= 0)
        {
            pre = clean[(dashIdx + 1)..];
            clean = clean[..dashIdx];
        }

        var parts = clean.Split('.');
        int major = parts.Length > 0 && parts[0].All(char.IsAsciiDigit) && int.TryParse(parts[0], out int m) ? m : 0;
        int minor = parts.Length > 1 && parts[1].All(char.IsAsciiDigit) && int.TryParse(parts[1], out int n) ? n : 0;
        int patch = parts.Length > 2 && parts[2].All(char.IsAsciiDigit) && int.TryParse(parts[2], out int p) ? p : 0;
        return (major, minor, patch, pre);
    }

    public static UpdateCheckResult ParseLatestReleaseJson(string currentVersion, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? tagEl.GetString() ?? ""
                : "";
            string htmlUrl = root.TryGetProperty("html_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                ? urlEl.GetString() ?? ""
                : "";
            string body = root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String
                ? bodyEl.GetString() ?? ""
                : "";

            if (string.IsNullOrWhiteSpace(tag))
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.OfflineOrFailed,
                    currentVersion, null, null, null,
                    "无法解析最新版本号，请稍后重试。");
            }

            if (!IsAllowedReleaseUrl(htmlUrl))
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.OfflineOrFailed,
                    currentVersion, tag, null, null,
                    "返回的发布页链接未通过安全白名单校验，已拦截。");
            }

            string normalizedLatest = tag.StartsWith('v') || tag.StartsWith('V') ? tag : $"v{tag}";
            string normalizedCurrent = currentVersion.StartsWith('v') || currentVersion.StartsWith('V') ? currentVersion : $"v{currentVersion}";

            if (CompareVersions(tag, currentVersion) > 0)
            {
                string summary = body.Length > 600 ? body[..600] + "…" : body;
                return new UpdateCheckResult(
                    UpdateCheckStatus.UpdateAvailable,
                    normalizedCurrent, normalizedLatest, htmlUrl, summary,
                    $"发现新版本 {normalizedLatest}（当前 {normalizedCurrent}）。");
            }

            return new UpdateCheckResult(
                UpdateCheckStatus.UpToDate,
                normalizedCurrent, normalizedLatest, htmlUrl, null,
                $"当前已是最新版本（{normalizedCurrent}）。");
        }
        catch (JsonException)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.OfflineOrFailed,
                currentVersion, null, null, null,
                "更新响应格式异常，请稍后重试。");
        }
    }

    public static async Task<UpdateCheckResult> CheckLatestAsync(
        string currentVersion,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        bool ownsClient = httpClient == null;
        var client = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            req.Headers.UserAgent.Clear();
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("SideSpan", currentVersion.TrimStart('v', 'V')));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                string msg = (int)resp.StatusCode == 403
                    ? "GitHub API 访问受限，请稍后再试或手动访问发布页。"
                    : $"检查更新失败（HTTP {(int)resp.StatusCode}），请稍后重试。";
                return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, currentVersion, null, null, null, msg);
            }

            string json = await resp.Content.ReadAsStringAsync(ct);
            return ParseLatestReleaseJson(currentVersion, json);
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.OfflineOrFailed,
                currentVersion, null, null, null,
                "检查更新超时，请确认网络连接后重试。");
        }
        catch (Exception)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.OfflineOrFailed,
                currentVersion, null, null, null,
                "当前无法连接 GitHub 检查更新，请确认外网连接或稍后再试。");
        }
        finally
        {
            if (ownsClient) client.Dispose();
        }
    }
}
