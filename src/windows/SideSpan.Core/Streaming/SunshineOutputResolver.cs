using System.Text;
using System.Text.RegularExpressions;
using SideSpan.Core.Display;

namespace SideSpan.Core.Streaming;

public sealed record SunshineLogSnapshot(
    string? ConfiguredOutputName,
    IReadOnlyDictionary<string, string> DisplayNameToGuid,
    string RawSlice);

/// <summary>
/// Dynamically resolves and verifies Sunshine's `{GUID}` `output_name` for the active virtual display.
/// P0-01 anti-leak invariant: NEVER treats a raw GDI display name (e.g. \\.\DISPLAY19) as a verified safe binding,
/// and parses ONLY the incremental log slice produced after the current private Sunshine launch.
/// </summary>
public static partial class SunshineOutputResolver
{
    public static string? ResolveForActiveVirtualDisplay(
        DisplayEntry? activeVirtualDisplay,
        string? sunshineLogPath = null,
        string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
            return explicitOverride.Trim();

        if (activeVirtualDisplay == null || string.IsNullOrWhiteSpace(activeVirtualDisplay.SourceGdiName))
            return null;

        if (!string.IsNullOrWhiteSpace(sunshineLogPath) && File.Exists(sunshineLogPath))
        {
            string logText = ReadSharedText(sunshineLogPath);
            string? matchedId = TryParseDeviceIdFromLog(logText, activeVirtualDisplay.SourceGdiName);
            if (IsGuidDeviceId(matchedId))
                return matchedId;
        }

        return null;
    }

    public static long GetCurrentFileLength(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return 0;
        try { return new FileInfo(path).Length; }
        catch (IOException) { return 0; }
    }

    public static string ReadIncrementalSlice(string? sunshineLogPath, long startOffset)
    {
        if (string.IsNullOrWhiteSpace(sunshineLogPath) || !File.Exists(sunshineLogPath))
            return string.Empty;

        try
        {
            using var fs = new FileStream(sunshineLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long safeOffset = startOffset < 0 || fs.Length < startOffset ? 0 : startOffset;
            if (safeOffset > 0)
                fs.Seek(safeOffset, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return sr.ReadToEnd();
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    public static SunshineLogSnapshot ParseLogSlice(string logSlice)
    {
        if (string.IsNullOrWhiteSpace(logSlice))
            return new SunshineLogSnapshot(null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), string.Empty);

        string? configured = null;
        foreach (Match cm in ConfiguredOutputRegex().Matches(logSlice))
        {
            string val = cm.Groups["val"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(val))
                configured = val;
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in DisplayPairRegex().Matches(logSlice))
        {
            string deviceId = m.Groups["id"].Value.Trim();
            string normDisplay = m.Groups["disp"].Value.Replace("\\\\", "\\").Trim().ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(normDisplay) && IsGuidDeviceId(deviceId))
                map[normDisplay] = deviceId;
        }

        return new SunshineLogSnapshot(configured, map, logSlice);
    }

    public static string? TryResolveGuidFromLogSlice(string? sunshineLogPath, long startOffset, string? liveGdiName)
    {
        if (string.IsNullOrWhiteSpace(liveGdiName))
            return null;

        string slice = ReadIncrementalSlice(sunshineLogPath, startOffset);
        var snap = ParseLogSlice(slice);
        string key = liveGdiName.Trim().ToUpperInvariant();
        return snap.DisplayNameToGuid.TryGetValue(key, out string? guid) && IsGuidDeviceId(guid) ? guid : null;
    }

    /// <summary>
    /// Verifies in the CURRENT launch's log slice that:
    /// 1) Sunshine enumerated `liveGdiName` with a valid `{GUID}`.
    /// 2) If `expectedOutputGuid` was specified, it matches that `{GUID}` (and matches logged `config: 'output_name'` if present).
    /// Returns the verified `{GUID}` or null.
    /// </summary>
    public static string? TryVerifyBoundGuidInLogSlice(
        string? sunshineLogPath,
        long startOffset,
        string? liveGdiName,
        string? expectedOutputGuid)
    {
        string slice = ReadIncrementalSlice(sunshineLogPath, startOffset);
        return VerifyBoundGuidFromSliceText(slice, liveGdiName, expectedOutputGuid);
    }

    public static string? VerifyBoundGuidFromSliceText(
        string logSlice,
        string? liveGdiName,
        string? expectedOutputGuid)
    {
        if (string.IsNullOrWhiteSpace(logSlice) || string.IsNullOrWhiteSpace(liveGdiName))
            return null;

        var snap = ParseLogSlice(logSlice);
        string key = liveGdiName.Trim().ToUpperInvariant();
        if (!snap.DisplayNameToGuid.TryGetValue(key, out string? actualGuid) || !IsGuidDeviceId(actualGuid))
            return null;

        if (!string.IsNullOrWhiteSpace(expectedOutputGuid))
        {
            if (!IsGuidDeviceId(expectedOutputGuid))
                return null;
            if (!string.Equals(actualGuid, expectedOutputGuid.Trim(), StringComparison.OrdinalIgnoreCase))
                return null;
            if (!string.IsNullOrWhiteSpace(snap.ConfiguredOutputName) &&
                !string.Equals(snap.ConfiguredOutputName, expectedOutputGuid.Trim(), StringComparison.OrdinalIgnoreCase))
                return null;
        }
        else
        {
            // When launched without an explicit output_name, we must still check that Sunshine didn't silently bind a DIFFERENT display.
            if (string.IsNullOrWhiteSpace(snap.ConfiguredOutputName) ||
                !string.Equals(snap.ConfiguredOutputName, actualGuid, StringComparison.OrdinalIgnoreCase))
                return null;
        }

        return actualGuid;
    }

    public static string? TryResolveGuidFromLog(string? sunshineLogPath, string? liveGdiName)
    {
        if (string.IsNullOrWhiteSpace(sunshineLogPath) || string.IsNullOrWhiteSpace(liveGdiName) || !File.Exists(sunshineLogPath))
            return null;

        try
        {
            return TryParseDeviceIdFromLog(ReadSharedText(sunshineLogPath), liveGdiName);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string ReadSharedText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return sr.ReadToEnd();
    }

    public static bool IsGuidDeviceId(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && value.Trim().StartsWith('{')
           && value.Trim().EndsWith('}')
           && Guid.TryParse(value.Trim(), out _);

    public static string? TryParseDeviceIdFromLog(string logContent, string liveGdiName)
    {
        if (string.IsNullOrWhiteSpace(logContent) || string.IsNullOrWhiteSpace(liveGdiName))
            return null;

        string targetNorm = liveGdiName.Trim().ToUpperInvariant();
        string? lastMatch = null;

        foreach (Match m in DisplayPairRegex().Matches(logContent))
        {
            string deviceId = m.Groups["id"].Value.Trim();
            string rawDisplay = m.Groups["disp"].Value.Replace("\\\\", "\\").Trim().ToUpperInvariant();
            if (rawDisplay == targetNorm && IsGuidDeviceId(deviceId))
                lastMatch = deviceId;
        }

        return lastMatch;
    }

    [GeneratedRegex(@"config:\s*'output_name'\s*=\s*(?<val>[^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConfiguredOutputRegex();

    [GeneratedRegex("\"device_id\"\\s*:\\s*\"(?<id>\\{[^}]+\\})\"\\s*,\\s*\"display_name\"\\s*:\\s*\"(?<disp>[^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DisplayPairRegex();
}
