using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SideSpan.Core.Display;

public sealed class RecoveryMarkerStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public RecoveryMarkerStore(string markerPath)
    {
        MarkerPath = Path.GetFullPath(markerPath);
    }

    public string MarkerPath { get; }

    public void WriteAtomic(RecoveryMarker marker)
    {
        ArgumentNullException.ThrowIfNull(marker);
        string? dir = Path.GetDirectoryName(MarkerPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = MarkerPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(marker, JsonOpts), new UTF8Encoding(false));
        File.Move(tmp, MarkerPath, overwrite: true);
    }

    public RecoveryMarker? TryRead()
    {
        if (!File.Exists(MarkerPath))
            return null;

        try
        {
            string json = File.ReadAllText(MarkerPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<RecoveryMarker>(json);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    public void DeleteIfExists()
    {
        if (File.Exists(MarkerPath))
            File.Delete(MarkerPath);
    }

    public static bool IsOwnerAlive(RecoveryMarker marker)
    {
        if (marker.OwnerPid <= 0)
            return false;

        try
        {
            using var proc = Process.GetProcessById(marker.OwnerPid);
            if (proc.HasExited)
                return false;
            return string.Equals(proc.ProcessName, marker.OwnerProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
