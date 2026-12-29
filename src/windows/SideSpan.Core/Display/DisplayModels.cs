namespace SideSpan.Core.Display;

public sealed record DisplayEntry(
    int PathIndex,
    bool IsActive,
    bool TargetAvailable,
    string SourceGdiName,
    string AdapterDevicePath,
    string MonitorDevicePath,
    string FriendlyName,
    ushort EdidManufactureId,
    ushort EdidProductCodeId,
    uint SourceId,
    uint TargetId,
    long AdapterLuidLow,
    int AdapterLuidHigh,
    uint SourceModeInfoIdx,
    uint TargetModeInfoIdx,
    uint Width,
    uint Height,
    int PositionX,
    int PositionY,
    double RefreshHz,
    uint Rotation,
    uint Scaling,
    uint Flags,
    uint OutputTechnology,
    bool IsPrimary,
    uint DpiX,
    uint DpiY);

public sealed record RescuedWindow(
    nint Handle,
    string Title,
    string ClassName,
    int OldX,
    int OldY,
    int NewX,
    int NewY,
    bool WasMinimized,
    string RectSource);

/// <summary>
/// Semantic crash-recovery marker persisted to disk (ZERO raw AdapterLuid bytes!).
/// Restore re-queries live DisplayConfig paths and resolves current LUIDs safely.
/// </summary>
public sealed record RecoveryMarker(
    string PrimaryMonitorDevicePath,
    string[] ActiveDevicePathsBefore,
    string TargetMonitorDevicePath,
    ushort TargetEdidMfg,
    ushort TargetEdidProd,
    int OwnerPid,
    string OwnerProcessName,
    DateTimeOffset StartedAtUtc,
    bool SunshineManaged,
    int? SunshinePid);

public sealed record DisplayEnableOptions(
    string? TargetMonitorDevicePath = null,
    string? MatchSubstring = null,
    string Side = "right",
    uint Width = 2560,
    uint Height = 1600,
    uint RefreshHz = 60);

public sealed record DisplayEnableResult(
    bool Success,
    bool AlreadyActive,
    int ValidateCode,
    int ApplyCode,
    DisplayEntry? TargetEntry,
    string Message);

public sealed record SemanticRestoreResult(
    bool Success,
    int ValidateCode,
    int ApplyCode,
    long RestoreMs,
    bool TargetStillActive,
    double PrimaryHzAfter,
    IReadOnlyList<RescuedWindow> RescuedWindows,
    string Message);

public interface IDisplayManager
{
    IReadOnlyList<DisplayEntry> EnumerateActive();
    IReadOnlyList<DisplayEntry> EnumerateAll();
    bool IsVirtualDisplayActive(string? monitorDevicePath = null, string? matchSubstring = null);
    DisplayEnableResult EnsureVirtualDisplayActive(DisplayEnableOptions options);
    RecoveryMarker CreateMarkerForTarget(DisplayEntry target, bool sunshineManaged, int? sunshinePid);
    SemanticRestoreResult RestoreFromMarker(RecoveryMarker marker, bool rescueWindows = true);
    RecoveryMarker? TryReadRecoveryMarker();
    void WriteRecoveryMarker(RecoveryMarker marker);
    void DeleteRecoveryMarker();
    SemanticRestoreResult? RecoverStaleMarkerIfAny();
}
