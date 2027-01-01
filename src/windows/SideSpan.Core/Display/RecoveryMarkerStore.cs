using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SideSpan.Core.Display;

public enum MarkerState { Missing, Valid, Damaged, Unreadable }

public sealed record MarkerRead(MarkerState State, RecoveryMarker? Marker = null)
{
    public string Reason => State switch
    {
        MarkerState.Damaged => "marker_damaged",
        MarkerState.Unreadable => "marker_unreadable",
        _ => "stale_recovery_failed"
    };

    public string Message => State switch
    {
        MarkerState.Damaged => "显示恢复记录损坏，请检查记录或导出诊断后点击「恢复主屏」重试。",
        MarkerState.Unreadable => "暂时无法读取显示恢复记录，请点击「恢复主屏」重试。",
        _ => "显示恢复未完成，请点击「恢复主屏」重试。"
    };

    public bool Matches(RecoveryMarker expected) => Marker is { } actual &&
        actual.ActiveDevicePathsBefore.SequenceEqual(expected.ActiveDevicePathsBefore) &&
        actual with { ActiveDevicePathsBefore = expected.ActiveDevicePathsBefore } == expected;
}

public sealed class RecoveryMarkerStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public RecoveryMarkerStore(string markerPath)
    {
        MarkerPath = Path.GetFullPath(markerPath);
    }

    public string MarkerPath { get; }

    private FileStream Claim() => new(MarkerPath + ".lock", FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    public void WriteAtomic(RecoveryMarker marker, RecoveryMarker? expected = null)
    {
        if (!IsValid(marker)) throw new InvalidDataException("Invalid recovery snapshot");
        Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
        using var claim = Claim();
        if (expected != null && (!TryRead().Matches(expected) ||
            !new MarkerRead(MarkerState.Valid, marker with
            {
                SunshinePid = expected.SunshinePid, PrivateSunshineExePath = expected.PrivateSunshineExePath,
                PrivateSunshineStartTimeUtc = expected.PrivateSunshineStartTimeUtc
            }).Matches(expected)))
            throw new IOException("Recovery snapshot changed");
        string tmp = MarkerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(marker, JsonOpts), new UTF8Encoding(false));
            if (expected == null) File.Move(tmp, MarkerPath);
            else File.Replace(tmp, MarkerPath, null);
        }
        finally { File.Delete(tmp); }
    }

    internal static bool IsValid(RecoveryMarker marker) =>
        marker.OwnerPid > 0 && !string.IsNullOrWhiteSpace(marker.OwnerProcessName) &&
        marker.StartedAtUtc != default && marker.ActiveDevicePathsBefore != null &&
        (!string.IsNullOrWhiteSpace(marker.TargetMonitorDevicePath) ||
            (marker.TargetEdidMfg != 0 && marker.TargetEdidProd != 0)) &&
        (!marker.ModifiedPreExistingTarget || (!marker.OwnedVddActivation && marker.PreExistingTargetMode != null)) &&
        (marker.PreExistingTargetMode is not { } mode || (!marker.OwnedVddActivation &&
            mode.Width > 0 && mode.Height > 0 && mode.RefreshHz > 0 && double.IsFinite(mode.RefreshHz) &&
            mode.Rotation is null or >= 1 and <= 4 && mode.Scaling is null or >= 1 and <= 5 or 128));

    public MarkerRead TryRead()
    {
        var result = Read(() => File.OpenRead(MarkerPath));
        if (result.State != MarkerState.Missing) return result;
        // PATH_NOT_FOUND can also mean a parent component is a regular file.
        for (var dir = Path.GetDirectoryName(MarkerPath); dir != null; dir = Path.GetDirectoryName(dir))
        {
            try
            {
                return File.GetAttributes(dir).HasFlag(FileAttributes.Directory)
                    ? result : new(MarkerState.Unreadable);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(MarkerState.Unreadable);
            }
        }
        return new(MarkerState.Unreadable);
    }

    internal static MarkerRead Read(Func<Stream> open)
    {
        try
        {
            using var reader = new StreamReader(open(), new UTF8Encoding(false, true));
            var marker = JsonSerializer.Deserialize<RecoveryMarker>(reader.ReadToEnd());
            return marker != null && IsValid(marker)
                ? new(MarkerState.Valid, marker) : new(MarkerState.Damaged);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(MarkerState.Missing);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            return new(MarkerState.Damaged);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(MarkerState.Unreadable);
        }
    }

    public void Delete(RecoveryMarker expected)
    {
        using var claim = Claim();
        if (!TryRead().Matches(expected)) throw new IOException("Recovery snapshot changed");
        File.Delete(MarkerPath);
        if (TryRead().State != MarkerState.Missing) throw new IOException("Recovery record remains");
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
        catch (ArgumentException) { return false; }
    }
}
