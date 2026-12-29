using System.Text.RegularExpressions;
using SideSpan.Core.Display;

namespace SideSpan.Core.Streaming;

/// <summary>
/// Dynamically resolves Sunshine's `output_name` for the active virtual display.
/// Never hardcodes a single machine's GUID; prefers explicit override, then matches
/// the live display's GDI name (e.g. \\.\DISPLAY19) against Sunshine's logged device_id JSON,
/// and falls back directly to the active virtual display's live GDI name.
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
            if (!string.IsNullOrWhiteSpace(matchedId))
                return matchedId;
        }

        return activeVirtualDisplay.SourceGdiName;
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
        using var sr = new StreamReader(fs);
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

        // Normalize "\\.\DISPLAY19" for comparison against JSON-escaped "\\\\.\\DISPLAY19"
        string targetNorm = liveGdiName.Trim().ToUpperInvariant();
        string? lastMatch = null;

        foreach (Match m in DisplayPairRegex().Matches(logContent))
        {
            string deviceId = m.Groups["id"].Value.Trim();
            string rawDisplay = m.Groups["disp"].Value.Replace("\\\\", "\\").Trim().ToUpperInvariant();
            if (rawDisplay == targetNorm && !string.IsNullOrWhiteSpace(deviceId))
                lastMatch = deviceId;
        }

        return lastMatch;
    }

    [GeneratedRegex("\"device_id\"\\s*:\\s*\"(?<id>\\{[^}]+\\})\"\\s*,\\s*\"display_name\"\\s*:\\s*\"(?<disp>[^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DisplayPairRegex();
}
