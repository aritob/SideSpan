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

public enum DisplayRestoreStatus
{
    Restored,
    OrphanVddDeactivated,
    NothingToRestore,
    SkippedNotOwned,
    TargetUnverified,
    Failed
}

public sealed record DisplayRestoreResult(
    DisplayRestoreStatus Status,
    string Message,
    int RescuedWindows,
    bool PersistedToDatabase)
{
    public bool IsOk => Status is not (DisplayRestoreStatus.Failed or DisplayRestoreStatus.TargetUnverified);
}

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
    int? SunshinePid,
    bool OwnedVddActivation = true,
    string? PrivateSunshineExePath = null,
    DateTimeOffset? PrivateSunshineStartTimeUtc = null,
    DisplayModeSnapshot? PreExistingTargetMode = null,
    bool ModifiedPreExistingTarget = false);

public sealed record DisplayModeSnapshot(uint Width, uint Height, double RefreshHz, int PositionX, int PositionY,
    uint? Rotation = null, uint? Scaling = null)
{
    public static DisplayModeSnapshot From(DisplayEntry e) =>
        new(e.Width, e.Height, e.RefreshHz, e.PositionX, e.PositionY, e.Rotation, e.Scaling);

    public bool Matches(DisplayEntry actual) =>
        Width == actual.Width && Height == actual.Height && Math.Abs(RefreshHz - actual.RefreshHz) <= 0.5 &&
        PositionX == actual.PositionX && PositionY == actual.PositionY &&
        (Rotation == null || Rotation == actual.Rotation) && (Scaling == null || Scaling == actual.Scaling);
}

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
    string Message,
    bool WasOwnedBySession = false,
    RecoveryMarker? PreActivationMarker = null,
    MarkerRead? BlockedBy = null,
    string? PreExistingTargetPath = null,
    bool SnapshotSaveFailed = false,
    bool NeedsTargetReview = false);

public sealed record SemanticRestoreResult(
    bool Success,
    int ValidateCode,
    int ApplyCode,
    long RestoreMs,
    bool TargetStillActive,
    double PrimaryHzAfter,
    IReadOnlyList<RescuedWindow> RescuedWindows,
    string Message,
    DisplayRestoreStatus Status = DisplayRestoreStatus.Restored,
    bool PersistedToDatabase = false,
    string? ProtectedTarget = null)
{
    public DisplayRestoreResult ToRestoreResult() => new(
        Status: !Success ? DisplayRestoreStatus.Failed : Status,
        Message: Message,
        RescuedWindows: RescuedWindows.Count,
        PersistedToDatabase: PersistedToDatabase);
}

public interface IDisplayManager
{
    IReadOnlyList<DisplayEntry> EnumerateActive();
    IReadOnlyList<DisplayEntry> EnumerateAll();
    bool IsVirtualDisplayActive(string? monitorDevicePath = null, string? matchSubstring = null);
    DisplayEnableResult EnsureVirtualDisplayActive(DisplayEnableOptions options);
    RecoveryMarker CreateMarkerForTarget(DisplayEntry target, bool sunshineManaged, int? sunshinePid);
    SemanticRestoreResult RestoreFromMarker(RecoveryMarker marker, bool rescueWindows = true);
    DisplayRestoreResult ReviewActiveTargets(HashSet<string> protectedPaths, string? matchSubstring);
    DisplayRestoreResult TryDeactivateOrphanVirtualDisplay(string? exactTargetPath = null, string? matchSubstring = null, string? knownSideSpanMonitorPath = null, bool rescueWindows = true, HashSet<string>? protectedPaths = null);
    MarkerRead TryReadRecoveryMarker();
    void WriteRecoveryMarker(RecoveryMarker marker, RecoveryMarker expected);
    SemanticRestoreResult? RecoverStaleMarkerIfAny();
}
