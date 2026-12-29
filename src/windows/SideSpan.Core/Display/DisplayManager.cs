using System.Diagnostics;
using SideSpan.Core.Storage;
using Windows.Win32.Devices.Display;

namespace SideSpan.Core.Display;

/// <summary>
/// Sole display layout manager on Windows.
/// Enforces idempotent virtual display activation (prevents validate=87), semantic crash markers (zero LUIDs),
/// safe teardown preserving primary refresh rate, and DWMWA_EXTENDED_FRAME_BOUNDS window rescue.
/// </summary>
public sealed class DisplayManager : IDisplayManager
{
    private readonly RecoveryMarkerStore _markerStore;
    private readonly DiagnosticLogger? _logger;
    private readonly object _lock = new();

    public DisplayManager(AppPaths paths, DiagnosticLogger? logger = null)
        : this(new RecoveryMarkerStore(paths.RecoveryMarkerPath), logger) { }

    public DisplayManager(RecoveryMarkerStore markerStore, DiagnosticLogger? logger = null)
    {
        _markerStore = markerStore;
        _logger = logger;
    }

    public IReadOnlyList<DisplayEntry> EnumerateActive()
        => DisplayTopology.Enumerate(activeOnly: true);

    public IReadOnlyList<DisplayEntry> EnumerateAll()
        => DisplayTopology.Enumerate(activeOnly: false);

    public bool IsVirtualDisplayActive(string? monitorDevicePath = null, string? matchSubstring = null)
    {
        var active = DisplayTopology.Enumerate(activeOnly: true);
        var matcher = BuildMatcher(monitorDevicePath, matchSubstring);
        return active.Any(matcher);
    }

    public DisplayEnableResult EnsureVirtualDisplayActive(DisplayEnableOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_lock)
        {
            var matcher = BuildMatcher(options.TargetMonitorDevicePath, options.MatchSubstring);
            var activeBefore = DisplayTopology.Enumerate(activeOnly: true);

            // Idempotency guard: if target virtual display is ALREADY active, do NOT re-apply SetDisplayConfig (prevents validate=87).
            var existingActive = activeBefore.FirstOrDefault(matcher);
            if (existingActive != null)
            {
                _logger?.Debug("Display", $"Virtual display already active (idempotent no-op): {existingActive.MonitorDevicePath}");
                return new DisplayEnableResult(
                    Success: true,
                    AlreadyActive: true,
                    ValidateCode: 0,
                    ApplyCode: 0,
                    TargetEntry: existingActive,
                    Message: "Virtual display is already active.");
            }

            var (basePaths, baseModes) = DisplayTopology.QueryRaw(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
            var (newPaths, newModes, target) = DisplayTopology.BuildExtendTopologyWithTargetMode(
                basePaths,
                baseModes,
                matcher,
                options.Side,
                options.Width,
                options.Height,
                options.RefreshHz);

            var baseFlags = SET_DISPLAY_CONFIG_FLAGS.SDC_USE_SUPPLIED_DISPLAY_CONFIG | SET_DISPLAY_CONFIG_FLAGS.SDC_ALLOW_CHANGES;
            var (valCode, appCode) = DisplayTopology.ValidateAndApply(newPaths, newModes, baseFlags, apply: true);

            bool ok = valCode == 0 && appCode == 0;
            if (!ok)
            {
                _logger?.Error("Display", $"Enable virtual display failed: validate={valCode}, apply={appCode}, path={target.MonitorDevicePath}");
                return new DisplayEnableResult(false, false, valCode, appCode, target,
                    $"SetDisplayConfig failed (validate={valCode}, apply={appCode}).");
            }

            var activeAfter = DisplayTopology.Enumerate(activeOnly: true);
            var resolved = activeAfter.FirstOrDefault(e =>
                string.Equals(e.MonitorDevicePath, target.MonitorDevicePath, StringComparison.OrdinalIgnoreCase)) ?? target;

            _logger?.Info("Display", $"Virtual display enabled: {resolved.MonitorDevicePath} {resolved.Width}x{resolved.Height}@{resolved.RefreshHz}Hz pos=({resolved.PositionX},{resolved.PositionY})");
            return new DisplayEnableResult(true, false, valCode, appCode, resolved, "Virtual display enabled.");
        }
    }

    public RecoveryMarker CreateMarkerForTarget(DisplayEntry target, bool sunshineManaged, int? sunshinePid)
        => CreateMarkerFromCurrent(target, sunshineManaged, sunshinePid);

    public static RecoveryMarker CreateMarkerFromCurrent(DisplayEntry target, bool sunshineManaged, int? sunshinePid)
    {
        var active = DisplayTopology.Enumerate(activeOnly: true);
        var primary = active.FirstOrDefault(e => e.IsPrimary) ?? active.FirstOrDefault();
        using var proc = Process.GetCurrentProcess();

        return new RecoveryMarker(
            PrimaryMonitorDevicePath: primary?.MonitorDevicePath ?? "",
            ActiveDevicePathsBefore: active
                .Where(e => !string.Equals(e.MonitorDevicePath, target.MonitorDevicePath, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.MonitorDevicePath)
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            TargetMonitorDevicePath: target.MonitorDevicePath,
            TargetEdidMfg: target.EdidManufactureId,
            TargetEdidProd: target.EdidProductCodeId,
            OwnerPid: proc.Id,
            OwnerProcessName: proc.ProcessName,
            StartedAtUtc: DateTimeOffset.UtcNow,
            SunshineManaged: sunshineManaged,
            SunshinePid: sunshinePid);
    }

    public SemanticRestoreResult RestoreFromMarker(RecoveryMarker marker, bool rescueWindows = true)
    {
        ArgumentNullException.ThrowIfNull(marker);
        lock (_lock)
        {
            var sw = Stopwatch.StartNew();
            var (livePaths, liveModes) = DisplayTopology.QueryRaw(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
            var liveActiveEntries = DisplayTopology.Enumerate(activeOnly: true);

            var keepIndices = new List<int>();
            bool foundTargetActive = false;

            for (int i = 0; i < livePaths.Length && i < liveActiveEntries.Count; i++)
            {
                var e = liveActiveEntries[i];
                bool isTarget =
                    (!string.IsNullOrEmpty(marker.TargetMonitorDevicePath) &&
                     string.Equals(e.MonitorDevicePath, marker.TargetMonitorDevicePath, StringComparison.OrdinalIgnoreCase)) ||
                    (string.IsNullOrEmpty(marker.TargetMonitorDevicePath) &&
                     e.EdidManufactureId == marker.TargetEdidMfg &&
                     e.EdidProductCodeId == marker.TargetEdidProd);

                if (isTarget)
                {
                    foundTargetActive = true;
                    continue;
                }

                bool wasActiveBefore = marker.ActiveDevicePathsBefore.Length == 0 ||
                    marker.ActiveDevicePathsBefore.Any(p => string.Equals(p, e.MonitorDevicePath, StringComparison.OrdinalIgnoreCase));
                bool isPrimary = string.Equals(e.MonitorDevicePath, marker.PrimaryMonitorDevicePath, StringComparison.OrdinalIgnoreCase) || e.IsPrimary;

                if (wasActiveBefore || isPrimary)
                    keepIndices.Add(i);
            }

            // Safety net: never apply an empty topology
            if (keepIndices.Count == 0 && livePaths.Length > 0)
            {
                var priEntry = liveActiveEntries.FirstOrDefault(e => e.IsPrimary) ?? liveActiveEntries[0];
                int idx = liveActiveEntries.IndexOf(priEntry);
                if (idx >= 0)
                    keepIndices.Add(idx);
            }

            if (!foundTargetActive)
            {
                var pri = liveActiveEntries.FirstOrDefault(e => e.IsPrimary);
                var rescuedAlready = rescueWindows ? WindowRescuer.RescueOffscreenWindows() : [];
                return new SemanticRestoreResult(
                    Success: true,
                    ValidateCode: 0,
                    ApplyCode: 0,
                    RestoreMs: sw.ElapsedMilliseconds,
                    TargetStillActive: false,
                    PrimaryHzAfter: pri?.RefreshHz ?? 0,
                    RescuedWindows: rescuedAlready,
                    Message: "Target virtual display was already inactive.");
            }

            var filteredPaths = keepIndices.Select(i => livePaths[i]).ToArray();
            var newModes = new List<Windows.Win32.Devices.Display.DISPLAYCONFIG_MODE_INFO>();
            for (int i = 0; i < filteredPaths.Length; i++)
            {
                var p = filteredPaths[i];
                uint sIdx = p.sourceInfo.Anonymous.modeInfoIdx;
                if (sIdx != DisplayTopology.InvalidModeIndex && sIdx < liveModes.Length)
                {
                    p.sourceInfo.Anonymous.modeInfoIdx = (uint)newModes.Count;
                    newModes.Add(liveModes[sIdx]);
                }
                uint tIdx = p.targetInfo.Anonymous.modeInfoIdx;
                if (tIdx != DisplayTopology.InvalidModeIndex && tIdx < liveModes.Length)
                {
                    p.targetInfo.Anonymous.modeInfoIdx = (uint)newModes.Count;
                    newModes.Add(liveModes[tIdx]);
                }
                filteredPaths[i] = p;
            }

            var baseFlags = SET_DISPLAY_CONFIG_FLAGS.SDC_USE_SUPPLIED_DISPLAY_CONFIG;
            var (valCode, appCode) = DisplayTopology.ValidateAndApply(filteredPaths, newModes.ToArray(), baseFlags, apply: true);
            long restoreMs = sw.ElapsedMilliseconds;

            List<RescuedWindow> rescued = [];
            if (valCode == 0 && appCode == 0 && rescueWindows)
            {
                Thread.Sleep(200);
                rescued = WindowRescuer.RescueOffscreenWindows();
            }

            var afterEntries = DisplayTopology.Enumerate(activeOnly: true);
            bool targetStill = afterEntries.Any(e =>
                !string.IsNullOrEmpty(marker.TargetMonitorDevicePath) &&
                string.Equals(e.MonitorDevicePath, marker.TargetMonitorDevicePath, StringComparison.OrdinalIgnoreCase));
            var priAfter = afterEntries.FirstOrDefault(e => e.IsPrimary);

            bool ok = valCode == 0 && appCode == 0 && !targetStill;
            _logger?.Info("Display", $"Semantic restore ok={ok} ms={restoreMs} primaryHz={priAfter?.RefreshHz ?? 0} rescued={rescued.Count} targetStill={targetStill}");

            return new SemanticRestoreResult(
                Success: ok,
                ValidateCode: valCode,
                ApplyCode: appCode,
                RestoreMs: restoreMs,
                TargetStillActive: targetStill,
                PrimaryHzAfter: priAfter?.RefreshHz ?? 0,
                RescuedWindows: rescued,
                Message: ok ? "Semantic restore succeeded." : $"Semantic restore failed (validate={valCode}, apply={appCode}, targetStill={targetStill}).");
        }
    }

    public RecoveryMarker? TryReadRecoveryMarker() => _markerStore.TryRead();

    public void WriteRecoveryMarker(RecoveryMarker marker) => _markerStore.WriteAtomic(marker);

    public void DeleteRecoveryMarker() => _markerStore.DeleteIfExists();

    public SemanticRestoreResult? RecoverStaleMarkerIfAny()
    {
        var marker = _markerStore.TryRead();
        if (marker == null)
            return null;

        if (RecoveryMarkerStore.IsOwnerAlive(marker))
        {
            _logger?.Warn("Display", $"Found active recovery marker owned by live PID {marker.OwnerPid}; skipping stale recovery.");
            return null;
        }

        _logger?.Warn("Display", $"Recovering stale marker from dead PID {marker.OwnerPid} ({marker.OwnerProcessName})...");
        var result = RestoreFromMarker(marker, rescueWindows: true);
        if (result.Success)
            _markerStore.DeleteIfExists();
        return result;
    }

    public static Func<DisplayEntry, bool> BuildMatcher(string? exactDevicePath, string? matchSubstring)
    {
        if (!string.IsNullOrWhiteSpace(exactDevicePath))
            return e => string.Equals(e.MonitorDevicePath, exactDevicePath, StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(matchSubstring))
            return e =>
                e.MonitorDevicePath.Contains(matchSubstring, StringComparison.OrdinalIgnoreCase) ||
                e.FriendlyName.Contains(matchSubstring, StringComparison.OrdinalIgnoreCase) ||
                e.AdapterDevicePath.Contains(matchSubstring, StringComparison.OrdinalIgnoreCase);

        return e =>
            e.MonitorDevicePath.Contains("MTT", StringComparison.OrdinalIgnoreCase) ||
            e.FriendlyName.Contains("VDD", StringComparison.OrdinalIgnoreCase);
    }
}
