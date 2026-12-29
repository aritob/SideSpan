using System.Text;
using System.Text.Json;

namespace SideSpan.Core.Storage;

public sealed record HostSettings
{
    public string? PreferredAdapterName { get; init; }
    public string VirtualDisplaySide { get; init; } = "right";
    public bool AutoStartEnabled { get; init; }
    public string? LastMacDmgPath { get; init; }
    public string Theme { get; init; } = "Dark";
    public string HostUuid { get; init; } = Guid.NewGuid().ToString("D").ToUpperInvariant();
    public string LastPairedDeviceName { get; init; } = "MacBook";
    public string? CachedVddMonitorPath { get; init; }
    public string? CachedVddSunshineOutputName { get; init; }
}

/// <summary>
/// Persists non-sensitive host preferences to %LOCALAPPDATA%\SideSpan\config\settings.json using atomic replace.
/// NEVER stores passwords, PINs, private keys, or SSH credentials.
/// </summary>
public sealed class HostSettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _filePath;

    public HostSettingsStore(AppPaths paths) : this(paths.SettingsFilePath) { }

    public HostSettingsStore(string filePath)
    {
        _filePath = Path.GetFullPath(filePath);
    }

    public string FilePath => _filePath;

    public HostSettings LoadOrCreate()
    {
        if (File.Exists(_filePath))
        {
            try
            {
                string json = File.ReadAllText(_filePath, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize<HostSettings>(json);
                if (parsed != null && !string.IsNullOrWhiteSpace(parsed.HostUuid))
                    return parsed;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // Fall through and regenerate clean defaults
            }
        }

        var defaults = new HostSettings();
        Save(defaults);
        return defaults;
    }

    public void Save(HostSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOpts), new UTF8Encoding(false));
        File.Move(tmp, _filePath, overwrite: true);
    }
}
