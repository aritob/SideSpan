using System.Diagnostics;
using SideSpan.Core.Storage;
using SideSpan.Core.Streaming;
using Windows.Win32.Devices.Display;

namespace SideSpan.Core.Display;

/// <summary>
/// Sole display layout manager on Windows.
/// Enforces:
/// - Atomic single-snapshot DisplayConfig queries (eliminates dual-sample index hazards, P2-11)
/// - Ownership-aware multi-monitor restore preserving newly attached physical displays (P1-07)
/// - Controlled SDC_SAVE_TO_DATABASE persistence on owned/orphan VDD teardown (FB-007)
/// - Pre-activation in-memory marker capture and zero fake-success fallbacks (P0-01)
/// </summary>
public sealed class DisplayManager : IDisplayManager
{
    private readonly RecoveryMarkerStore _markerStore;
    private readonly DiagnosticLogger? _logger;
    private readonly object _lock = new();

    internal Action<RecoveryMarker> CreateSnapshot { get; init; }
    internal Func<QUERY_DISPLAY_CONFIG_FLAGS, DisplaySnapshot> Query { get; init; } = DisplayTopology.QuerySnapshot;
    internal Func<DISPLAYCONFIG_PATH_INFO[], DISPLAYCONFIG_MODE_INFO[], SET_DISPLAY_CONFIG_FLAGS, (int, int)> Apply { get; init; }
        = (paths, modes, flags) => DisplayTopology.ValidateAndApply(paths, modes, flags, apply: true);
    internal Func<IReadOnlyList<RescuedWindow>> Rescue { get; init; } = () => WindowRescuer.RescueOffscreenWindows();

    internal Func<DisplayEntry, IReadOnlyList<RescuedWindow>> RescueMonitor { get; init; } = screen =>
        WindowRescuer.RescueWindowsOnMonitorRect(screen.PositionX, screen.PositionY,
            screen.PositionX + (int)screen.Width, screen.PositionY + (int)screen.Height);

    public DisplayManager(AppPaths paths, DiagnosticLogger? logger = null)
        : this(new RecoveryMarkerStore(paths.RecoveryMarkerPath), logger) { }

    public DisplayManager(RecoveryMarkerStore markerStore, DiagnosticLogger? logger = null)
    {
        _markerStore = markerStore;
        CreateSnapshot = marker => markerStore.WriteAtomic(marker);
        _logger = logger;
    }

    public IReadOnlyList<DisplayEntry> EnumerateActive()
        => DisplayTopology.Enumerate(activeOnly: true);

    public IReadOnlyList<DisplayEntry> EnumerateAll()
        => DisplayTopology.Enumerate(activeOnly: false);

    public bool IsVirtualDisplayActive(string? monitorDevicePath = null, string? matchSubstring = null)
    {
        var snapshot = Query(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
        if (!snapshot.HasKnownActiveTargets) throw new InvalidOperationException("无法确认活动显示路径。");
        var active = snapshot.Displays;
        var matcher = BuildMatcher(monitorDevicePath, matchSubstring);
        return active.Any(e => e.IsActive && matcher(e));
    }

    public static bool IsLikelyVirtualDisplay(DisplayEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return BuildMatcher(null, null)(entry);
    }

    /// <summary>
    /// Builds deduplicated 3-level safe mode fallback chain:
    /// 1) Requested (width, height, fps)
    /// 2) Same resolution at 60 Hz
    /// 3) Safe baseline 2560x1600 @ 60 Hz
    /// </summary>
    public static IReadOnlyList<(uint Width, uint Height, uint RefreshHz)> BuildFallbackModeCandidates(
        uint requestedWidth,
        uint requestedHeight,
        uint requestedRefreshHz,
        uint safeWidth = 2560,
        uint safeHeight = 1600,
        uint safeRefreshHz = 60)
    {
        var list = new List<(uint, uint, uint)>(3);
        void AddUnique(uint w, uint h, uint hz)
        {
            if (w < 640 || h < 480 || hz < 24) return;
            if (!list.Contains((w, h, hz))) list.Add((w, h, hz));
        }

        AddUnique(requestedWidth, requestedHeight, requestedRefreshHz);
        AddUnique(requestedWidth, requestedHeight, 60);
        AddUnique(safeWidth, safeHeight, safeRefreshHz);
        return list;
    }

    /// <summary>
    /// Pure selection logic for ownership-aware multi-monitor restore:
    /// - Preserves ALL non-target currently active displays (including a 3rd physical monitor plugged in mid-session).
    /// - Removes ONLY the target display matching the marker (and only when OwnedVddActivation == true).
    /// - Never returns an empty keep set when at least one display is active.
    /// </summary>
    public static (List<int> KeepIndices, bool FoundTargetActive, bool SkippedNotOwned) SelectKeepIndicesForRestore(
        IReadOnlyList<DisplayEntry> liveActive,
        RecoveryMarker marker)
    {
        ArgumentNullException.ThrowIfNull(liveActive);
        ArgumentNullException.ThrowIfNull(marker);

        if (!marker.OwnedVddActivation)
        {
            var allIdx = Enumerable.Range(0, liveActive.Count).ToList();
            bool targetPresent = liveActive.Any(e => MatchesMarkerTarget(e, marker));
            return (allIdx, targetPresent, SkippedNotOwned: true);
        }

        var keepIndices = new List<int>(liveActive.Count);
        bool foundTargetActive = false;

        for (int i = 0; i < liveActive.Count; i++)
        {
            if (MatchesMarkerTarget(liveActive[i], marker))
            {
                foundTargetActive = true;
                continue;
            }
            keepIndices.Add(i);
        }

        // Safety net: never apply an empty topology
        if (keepIndices.Count == 0 && liveActive.Count > 0)
        {
            var pri = liveActive.FirstOrDefault(e => e.IsPrimary && !MatchesMarkerTarget(e, marker))
                ?? liveActive.FirstOrDefault(e => !IsLikelyVirtualDisplay(e))
                ?? liveActive[0];
            int idx = IndexOfEntry(liveActive, pri);
            if (idx >= 0) keepIndices.Add(idx);
        }

        return (keepIndices, foundTargetActive, SkippedNotOwned: false);
    }

    public DisplayEnableResult EnsureVirtualDisplayActive(DisplayEnableOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_lock)
        {
            var prior = _markerStore.TryRead();
            if (prior.State != MarkerState.Missing)
                return Blocked(prior);

            var matcher = BuildMatcher(options.TargetMonitorDevicePath, options.MatchSubstring);
            DisplayEntry? existingActive = null;
            DisplayEnableResult Unverified() => new(false, false, -1, -1, null,
                "无法确认活动显示路径，布局未改动。请点击「恢复主屏」复查。",
                PreExistingTargetPath: existingActive?.MonitorDevicePath, NeedsTargetReview: true);

            DisplaySnapshot activeSnapshot, allSnapshot;
            DISPLAYCONFIG_PATH_INFO[] basePaths;
            DISPLAYCONFIG_MODE_INFO[] baseModes;
            DisplayEntry? plannedTarget;
            try
            {
                activeSnapshot = Query(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
                // Keep positive evidence even if a different active path is unidentified.
                existingActive = DisplayTopology.SelectTargetCandidate(activeSnapshot.Paths, activeSnapshot,
                    e => e.IsActive && !string.IsNullOrWhiteSpace(e.MonitorDevicePath) && matcher(e));
                if (!activeSnapshot.HasKnownActiveTargets) return Unverified();
                allSnapshot = Query(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ALL_PATHS);
                if (!SameActivePaths(activeSnapshot, allSnapshot)) return Unverified();

                basePaths = activeSnapshot.Paths;
                baseModes = activeSnapshot.Modes;
                if (existingActive != null)
                {
                    var keep = Enumerable.Range(0, activeSnapshot.Displays.Count)
                        .Where(i => !string.Equals(activeSnapshot.Displays[i].MonitorDevicePath,
                            existingActive.MonitorDevicePath, StringComparison.OrdinalIgnoreCase));
                    (basePaths, baseModes) = DisplayTopology.CloneKeepingIndices(activeSnapshot, keep);
                }
                plannedTarget = DisplayTopology.SelectTargetCandidate(basePaths, allSnapshot, matcher);
            }
            catch (Exception ex)
            {
                _logger?.Warn("Display", $"Pre-activation query failed ({ex.GetType().Name})");
                return Unverified();
            }

            bool ownedBySession = existingActive == null;
            if (plannedTarget is not { TargetAvailable: true } || string.IsNullOrWhiteSpace(plannedTarget.MonitorDevicePath))
                return existingActive != null || plannedTarget?.IsActive == true ? Unverified() :
                    new DisplayEnableResult(false, false, -1, -1, null, "目标虚拟屏不可用或缺少设备路径。");

            string exactTargetPath = plannedTarget.MonitorDevicePath;
            bool ExactTarget(DisplayEntry e) => string.Equals(e.MonitorDevicePath, exactTargetPath, StringComparison.OrdinalIgnoreCase);
            if (plannedTarget.IsActive != (existingActive != null) || (existingActive != null && !ExactTarget(existingActive)))
                return Unverified();

            // Idempotency guard: if target virtual display is ALREADY active at matching mode, skip SetDisplayConfig.
            if (existingActive != null &&
                existingActive.Width == options.Width &&
                existingActive.Height == options.Height &&
                Math.Abs(existingActive.RefreshHz - options.RefreshHz) <= 1.0 &&
                existingActive.Rotation == 1 && existingActive.Scaling == 1)
            {
                var preMarkerIdemp = BuildMarkerFromSnapshot(activeSnapshot.Displays, existingActive, ownedVddActivation: false, sunshineManaged: true, sunshinePid: null)
                    with { PreExistingTargetMode = DisplayModeSnapshot.From(existingActive) };
                if (TrySaveSnapshot(preMarkerIdemp) is { } failure) return failure;
                _logger?.Debug("Display", $"Virtual display already active at matching mode (idempotent no-op): {existingActive.MonitorDevicePath} {existingActive.Width}x{existingActive.Height}@{existingActive.RefreshHz}Hz");
                return new DisplayEnableResult(
                    Success: true,
                    AlreadyActive: true,
                    ValidateCode: 0,
                    ApplyCode: 0,
                    TargetEntry: existingActive,
                    Message: "Virtual display is already active.",
                    WasOwnedBySession: false,
                    PreActivationMarker: preMarkerIdemp);
            }

            var preMarker = BuildMarkerFromSnapshot(
                activeSnapshot.Displays,
                plannedTarget,
                ownedVddActivation: ownedBySession,
                sunshineManaged: true,
                sunshinePid: null);

            if (existingActive != null)
                preMarker = preMarker with { PreExistingTargetMode = DisplayModeSnapshot.From(existingActive), ModifiedPreExistingTarget = true };

            if (TrySaveSnapshot(preMarker) is { } saveFailure) return saveFailure;
            try
            {
                return ApplyCandidates();
            }
            catch (Exception ex)
            {
                _logger?.Error("Display", $"Activation after snapshot failed ({ex.GetType().Name})");
                return new(false, false, -1, -1, null, "启屏后核验异常。", ownedBySession, preMarker);
            }

            DisplayEnableResult ApplyCandidates()
            {
                var candidates = BuildFallbackModeCandidates(options.Width, options.Height, options.RefreshHz);
                // NEVER pass SDC_SAVE_TO_DATABASE when enabling the temporary virtual display.
                var baseFlags = SET_DISPLAY_CONFIG_FLAGS.SDC_USE_SUPPLIED_DISPLAY_CONFIG | SET_DISPLAY_CONFIG_FLAGS.SDC_ALLOW_CHANGES;

                int lastVal = -1, lastApp = -1;
                DisplayEntry? lastTarget = plannedTarget;
                for (int c = 0; c < candidates.Count; c++)
                {
                    var (candW, candH, candHz) = candidates[c];
                    var (newPaths, newModes, target) = DisplayTopology.BuildExtendTopologyWithTargetMode(
                        basePaths,
                        baseModes,
                        allSnapshot,
                        ExactTarget,
                        options.Side,
                        candW,
                        candH,
                        candHz);

                    var (valCode, appCode) = Apply(newPaths, newModes, baseFlags);
                    lastVal = valCode;
                    lastApp = appCode;
                    lastTarget = target;

                    if (valCode == 0 && appCode == 0)
                    {
                        // Re-snapshot and strictly verify target MonitorDevicePath is actually active (NO `?? target` fake success!)
                        var afterSnapshot = Query(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
                        var resolved = afterSnapshot.Displays.FirstOrDefault(e =>
                            e.IsActive &&
                            ExactTarget(e));

                        if (!afterSnapshot.HasKnownActiveTargets || resolved == null)
                        {
                            _logger?.Error("Display", "Cannot verify active display paths after SetDisplayConfig. Rolling back.");
                            return new DisplayEnableResult(
                                Success: false,
                                AlreadyActive: false,
                                ValidateCode: valCode,
                                ApplyCode: appCode,
                                TargetEntry: null,
                                Message: "Virtual display did not become active after SetDisplayConfig.",
                                WasOwnedBySession: ownedBySession,
                                PreActivationMarker: preMarker);
                        }

                        bool fellBack = candW != options.Width || candH != options.Height || candHz != options.RefreshHz;
                        if (fellBack)
                            _logger?.Warn("Display", $"Requested {options.Width}x{options.Height}@{options.RefreshHz}Hz unsupported; safely fell back to {resolved.Width}x{resolved.Height}@{resolved.RefreshHz}Hz.");
                        else
                            _logger?.Info("Display", $"Virtual display enabled (owned={ownedBySession}): {resolved.MonitorDevicePath} {resolved.Width}x{resolved.Height}@{resolved.RefreshHz}Hz pos=({resolved.PositionX},{resolved.PositionY}) gdi={resolved.SourceGdiName}");

                        return new DisplayEnableResult(
                            Success: true,
                            AlreadyActive: false,
                            ValidateCode: valCode,
                            ApplyCode: appCode,
                            TargetEntry: resolved,
                            Message: fellBack ? $"Fallback to {resolved.Width}x{resolved.Height}@{resolved.RefreshHz:0}Hz." : "Virtual display enabled.",
                            WasOwnedBySession: ownedBySession,
                            PreActivationMarker: preMarker);
                    }

                    _logger?.Warn("Display", $"Candidate mode {candW}x{candH}@{candHz}Hz failed (validate={valCode}, apply={appCode}); trying fallback if available.");
                }

                _logger?.Error("Display", $"Enable virtual display failed after {candidates.Count} candidate(s): validate={lastVal}, apply={lastApp}");
                return new DisplayEnableResult(false, false, lastVal, lastApp, lastTarget,
                    $"SetDisplayConfig failed (validate={lastVal}, apply={lastApp}).",
                    WasOwnedBySession: false,
                    PreActivationMarker: preMarker);
            }
        }
    }

    public RecoveryMarker CreateMarkerForTarget(DisplayEntry target, bool sunshineManaged, int? sunshinePid)
        => CreateMarkerFromCurrent(target, sunshineManaged, sunshinePid);

    public static RecoveryMarker CreateMarkerFromCurrent(
        DisplayEntry target,
        bool sunshineManaged,
        int? sunshinePid,
        bool ownedVddActivation = true,
        string? privateSunshineExePath = null,
        DateTimeOffset? privateSunshineStartTimeUtc = null)
    {
        var snapshot = DisplayTopology.QuerySnapshot(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
        if (!snapshot.HasKnownActiveTargets) throw new InvalidOperationException("无法确认活动显示路径。");
        var active = snapshot.Displays;
        return BuildMarkerFromSnapshot(active, target, ownedVddActivation, sunshineManaged, sunshinePid, privateSunshineExePath, privateSunshineStartTimeUtc);
    }

    internal static RecoveryMarker BuildMarkerFromSnapshot(
        IReadOnlyList<DisplayEntry> activeSnapshot,
        DisplayEntry target,
        bool ownedVddActivation,
        bool sunshineManaged,
        int? sunshinePid,
        string? privateSunshineExePath = null,
        DateTimeOffset? privateSunshineStartTimeUtc = null)
    {
        var primary = activeSnapshot.FirstOrDefault(e => e.IsPrimary && !string.Equals(e.MonitorDevicePath, target.MonitorDevicePath, StringComparison.OrdinalIgnoreCase))
            ?? activeSnapshot.FirstOrDefault(e => e.IsPrimary)
            ?? activeSnapshot.FirstOrDefault();
        using var proc = Process.GetCurrentProcess();

        return new RecoveryMarker(
            PrimaryMonitorDevicePath: primary?.MonitorDevicePath ?? "",
            ActiveDevicePathsBefore: activeSnapshot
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
            SunshinePid: sunshinePid,
            OwnedVddActivation: ownedVddActivation,
            PrivateSunshineExePath: privateSunshineExePath,
            PrivateSunshineStartTimeUtc: privateSunshineStartTimeUtc);
    }

    public SemanticRestoreResult RestoreFromMarker(RecoveryMarker marker, bool rescueWindows = true)
    {
        ArgumentNullException.ThrowIfNull(marker);
        lock (_lock)
        {
            var target = ResolveTarget(marker);
            if (target == null) return Failure("无法唯一确认虚拟屏。");
            return RestoreVerified(marker, target, rescueWindows);
        }
    }

    private SemanticRestoreResult RestoreVerified(RecoveryMarker marker, RecoveryMarker target, bool rescueWindows)
    {
        if (!_markerStore.TryRead().Matches(marker)) return Failure("显示恢复记录已变化。");
        var result = RestoreFromMarkerUnlocked(target, rescueWindows);
        if (!result.Success) return result;
        _markerStore.Delete(marker);
        return result with { ProtectedTarget = target.OwnedVddActivation ? null : target.TargetMonitorDevicePath };
    }

    private static bool SameActivePaths(DisplaySnapshot active, DisplaySnapshot all) =>
        active.HasKnownActiveTargets && all.HasKnownActiveTargets &&
        active.Displays.Where(e => e.IsActive).Select(e => e.MonitorDevicePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(all.Displays.Where(e => e.IsActive).Select(e => e.MonitorDevicePath));

    // No layout was applied. This pass can protect a screen, never remove one.
    public DisplayRestoreResult ReviewActiveTargets(HashSet<string> protectedPaths, string? matchSubstring)
    {
        lock (_lock)
        {
            var active = Query(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
            if (!active.HasKnownActiveTargets ||
                !SameActivePaths(active, Query(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ALL_PATHS)))
                return new(DisplayRestoreStatus.TargetUnverified, "显示路径仍无法确认，请点击「恢复主屏」重试。", 0, false);

            var matcher = BuildMatcher(null, matchSubstring);
            foreach (var screen in active.Displays.Where(e => e.IsActive && matcher(e)))
                protectedPaths.Add(screen.MonitorDevicePath);
            return CheckOrphanProtection(active, protectedPaths) ??
                new(DisplayRestoreStatus.NothingToRestore, "已复查显示布局，无需恢复。", 0, false);
        }
    }

    internal static DisplayRestoreResult? CheckOrphanProtection(DisplaySnapshot live, HashSet<string>? protectedPaths)
    {
        if (!live.HasKnownActiveTargets)
            return new(DisplayRestoreStatus.TargetUnverified, "无法确认活动显示路径，已保留现有布局。", 0, false);
        if (protectedPaths == null) return null;
        protectedPaths.RemoveWhere(path => !live.Displays.Any(e => e.IsActive &&
            path.Equals(e.MonitorDevicePath, StringComparison.OrdinalIgnoreCase)));
        return protectedPaths.Count == 0 ? null :
            new(DisplayRestoreStatus.SkippedNotOwned, "保留连接前已启用的虚拟屏。", 0, false);
    }

    public DisplayRestoreResult TryDeactivateOrphanVirtualDisplay(string? exactTargetPath = null, string? matchSubstring = null, string? knownSideSpanMonitorPath = null, bool rescueWindows = true, HashSet<string>? protectedPaths = null)
    {
        lock (_lock)
        {
            var record = _markerStore.TryRead();
            if (record.State != MarkerState.Missing) return Failure(record.Message).ToRestoreResult();
            var sw = Stopwatch.StartNew();
            var liveSnapshot = Query(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
            if (CheckOrphanProtection(liveSnapshot, protectedPaths) is { } blocked) return blocked;
            var matcher = BuildMatcher(null, matchSubstring);

            var activeVirtuals = liveSnapshot.Displays.Where(e => e.IsActive && matcher(e)).ToList();
            if (activeVirtuals.Count == 0)
            {
                return new DisplayRestoreResult(
                    DisplayRestoreStatus.NothingToRestore,
                    "当前未检测到启用中的虚拟副屏，无需恢复。",
                    RescuedWindows: 0,
                    PersistedToDatabase: false);
            }

            var selected = SelectOrphan(activeVirtuals, exactTargetPath, knownSideSpanMonitorPath);
            if (selected == null)
                return new DisplayRestoreResult(DisplayRestoreStatus.TargetUnverified,
                    "无法确认虚拟屏归属，已保留现有布局。" + string.Join("、", activeVirtuals.Select(e => e.FriendlyName)), 0, false);
            activeVirtuals = [selected];
            var activePhysicals = liveSnapshot.Displays.Where(e => e.IsActive && !matcher(e) && !IsLikelyVirtualDisplay(e)).ToList();
            if (activePhysicals.Count == 0)
            {
                _logger?.Error("Display", "Refusing to deactivate orphan VDD: no active physical monitor remains.");
                return new DisplayRestoreResult(
                    DisplayRestoreStatus.Failed,
                    "未检测到活跃的物理主屏，已中止关闭虚拟屏以免黑屏。",
                    RescuedWindows: 0,
                    PersistedToDatabase: false);
            }

            var rescued = new List<RescuedWindow>();
            if (rescueWindows)
            {
                foreach (var vdd in activeVirtuals)
                    rescued.AddRange(RescueMonitor(vdd));
            }

            var keepIndices = Enumerable.Range(0, liveSnapshot.Displays.Count)
                .Where(i => liveSnapshot.Displays[i] != selected)
                .ToList();
            var (filteredPaths, filteredModes) = DisplayTopology.CloneKeepingIndices(liveSnapshot, keepIndices);

            var (valCode, appCode, persisted) = ApplyWithOptionalPersist(filteredPaths, filteredModes, persistToDatabase: true);

            if (valCode == 0 && appCode == 0 && rescueWindows)
            {
                Thread.Sleep(200);
                rescued.AddRange(Rescue());
            }

            var afterSnapshot = Query(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
            bool anyVirtualStillActive = afterSnapshot.Displays.Any(e => e.IsActive && string.Equals(e.MonitorDevicePath, selected.MonitorDevicePath, StringComparison.OrdinalIgnoreCase));
            bool ok = valCode == 0 && appCode == 0 && !anyVirtualStillActive &&
                afterSnapshot.HasKnownActiveTargets &&
                afterSnapshot.Displays.Any(e => e.IsActive && !matcher(e) && !IsLikelyVirtualDisplay(e));
            int distinctRescued = rescued.Select(r => r.Handle).Distinct().Count();

            _logger?.Info("Display", $"Orphan VDD cleanup ok={ok} ms={sw.ElapsedMilliseconds} persisted={persisted} rescued={distinctRescued} stillActive={anyVirtualStillActive}");

            if (!ok)
            {
                return new DisplayRestoreResult(
                    DisplayRestoreStatus.Failed,
                    $"清理残留虚拟副屏失败（validate={valCode}, apply={appCode}, stillActive={anyVirtualStillActive}）。",
                    distinctRescued,
                    persisted);
            }

            string persistNote = persisted ? "已同步写入系统显示配置。" : "已完成当前会话恢复（持久化写入降级）。";
            return new DisplayRestoreResult(
                DisplayRestoreStatus.OrphanVddDeactivated,
                $"已关闭残留虚拟副屏（拉回 {distinctRescued} 个窗口），{persistNote}",
                distinctRescued,
                persisted);
        }
    }

    public static DisplayEntry? SelectDisplayForUi(IReadOnlyList<DisplayEntry> all,
        string? activeTargetPath, string? cachedTargetPath, Func<DisplayEntry, bool> matcher)
    {
        if (!string.IsNullOrWhiteSpace(activeTargetPath))
            return all.FirstOrDefault(e => e.IsActive && string.Equals(e.MonitorDevicePath, activeTargetPath, StringComparison.OrdinalIgnoreCase));

        var candidates = all.Where(matcher);
        return candidates.OrderByDescending(e => !string.IsNullOrWhiteSpace(cachedTargetPath) &&
            string.Equals(e.MonitorDevicePath, cachedTargetPath, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(e => e.IsActive).FirstOrDefault();
    }

    public static DisplayEntry? SelectOrphan(IReadOnlyList<DisplayEntry> candidates, string? exact, string? known)
    {
        if (string.IsNullOrWhiteSpace(exact) && candidates.Count != 1) return null;
        string? path = string.IsNullOrWhiteSpace(exact) ? known : exact;
        var matches = candidates.Where(e => !string.IsNullOrWhiteSpace(e.MonitorDevicePath) &&
            (string.IsNullOrWhiteSpace(path) || string.Equals(e.MonitorDevicePath, path, StringComparison.OrdinalIgnoreCase))).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private SemanticRestoreResult RestoreFromMarkerUnlocked(RecoveryMarker marker, bool rescueWindows)
    {
        var sw = Stopwatch.StartNew();
        var liveSnapshot = Query(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
        var matching = liveSnapshot.Displays.Where(e => MatchesMarkerTarget(e, marker)).ToArray();
        if (!liveSnapshot.HasKnownActiveTargets)
            return Failure("无法确认活动显示路径。");
        if (matching.Length > 1 || matching.Any(e => !IsLikelyVirtualDisplay(e)))
            return Failure("无法确认目标虚拟屏归属。");
        var (keepIndices, foundTargetActive, skippedNotOwned) = SelectKeepIndicesForRestore(liveSnapshot.Displays, marker);

        if (skippedNotOwned && marker.ModifiedPreExistingTarget && marker.PreExistingTargetMode is { } original)
        {
            bool Target(DisplayEntry e) => string.Equals(e.MonitorDevicePath, marker.TargetMonitorDevicePath, StringComparison.OrdinalIgnoreCase);
            var current = liveSnapshot.Displays.FirstOrDefault(Target);
            int validate = -1, apply = -1;
            if (current != null && original.Matches(current))
                return new(true, 0, 0, sw.ElapsedMilliseconds, true,
                    liveSnapshot.Displays.FirstOrDefault(e => e.IsPrimary)?.RefreshHz ?? 0, [], "原有虚拟屏模式未变化。");
            if (current != null && liveSnapshot.Displays.Any(e => !Target(e)))
            {
                var indices = Enumerable.Range(0, liveSnapshot.Displays.Count).Where(i => !Target(liveSnapshot.Displays[i]));
                var (paths, modes) = DisplayTopology.CloneKeepingIndices(liveSnapshot, indices);
                var (next, parameters, _) = DisplayTopology.BuildExtendTopologyWithTargetMode(paths, modes,
                    liveSnapshot, Target, "right", original.Width, original.Height, (uint)Math.Round(original.RefreshHz), original);
                (validate, apply, _) = ApplyWithOptionalPersist(next, parameters, persistToDatabase: false);
            }
            var verified = Query(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
            if (!verified.HasKnownActiveTargets) return Failure("无法核验活动显示路径。");
            var after = verified.Displays;
            var restored = after.FirstOrDefault(Target);
            bool success = validate == 0 && apply == 0 && restored != null && original.Matches(restored);
            return new SemanticRestoreResult(success, validate, apply, sw.ElapsedMilliseconds, restored != null,
                after.FirstOrDefault(e => e.IsPrimary)?.RefreshHz ?? 0, success && rescueWindows ? Rescue() : [],
                success ? "已还原原有虚拟屏的模式和位置。" : "无法确认原有虚拟屏模式，已保留恢复记录。",
                success ? DisplayRestoreStatus.Restored : DisplayRestoreStatus.Failed);
        }

        if (skippedNotOwned)
        {
            var pri = liveSnapshot.Displays.FirstOrDefault(e => e.IsPrimary);
            var rescuedSkip = rescueWindows ? Rescue() : [];
            _logger?.Info("Display", $"Skipping VDD deactivation because session did not own activation (target={marker.TargetMonitorDevicePath}).");
            return new SemanticRestoreResult(
                Success: true,
                ValidateCode: 0,
                ApplyCode: 0,
                RestoreMs: sw.ElapsedMilliseconds,
                TargetStillActive: foundTargetActive,
                PrimaryHzAfter: pri?.RefreshHz ?? 0,
                RescuedWindows: rescuedSkip,
                Message: "该虚拟副屏在连接前已处于启用状态，本次仅停止串流并保留原显示布局。",
                Status: DisplayRestoreStatus.SkippedNotOwned,
                PersistedToDatabase: false);
        }

        if (!foundTargetActive)
        {
            var pri = liveSnapshot.Displays.FirstOrDefault(e => e.IsPrimary);
            if (!liveSnapshot.Displays.Any(e => e.IsActive && !IsLikelyVirtualDisplay(e)))
                return Failure("无法确认活动物理屏。");
            var rescuedAlready = rescueWindows ? Rescue() : [];
            return new SemanticRestoreResult(
                Success: true,
                ValidateCode: 0,
                ApplyCode: 0,
                RestoreMs: sw.ElapsedMilliseconds,
                TargetStillActive: false,
                PrimaryHzAfter: pri?.RefreshHz ?? 0,
                RescuedWindows: rescuedAlready,
                Message: "目标虚拟副屏已处于关闭状态。",
                Status: DisplayRestoreStatus.NothingToRestore,
                PersistedToDatabase: false);
        }

        // Verify at least one active physical display remains in keep set before persisting removal.
        bool hasActivePhysicalAfter = keepIndices.Any(i => liveSnapshot.Displays[i].IsActive && !IsLikelyVirtualDisplay(liveSnapshot.Displays[i]));
        if (!hasActivePhysicalAfter)
        {
            _logger?.Error("Display", "Refusing to deactivate target VDD because no active physical display would remain.");
            return new SemanticRestoreResult(
                Success: false,
                ValidateCode: -1,
                ApplyCode: -1,
                RestoreMs: sw.ElapsedMilliseconds,
                TargetStillActive: true,
                PrimaryHzAfter: 0,
                RescuedWindows: [],
                Message: "未检测到可保留的活跃物理主屏，已中止关闭虚拟屏以免黑屏。",
                Status: DisplayRestoreStatus.Failed,
                PersistedToDatabase: false);
        }

        // Rescue windows currently sitting on the target virtual display BEFORE deactivation.
        var rescued = new List<RescuedWindow>();
        if (rescueWindows)
        {
            var targetLive = liveSnapshot.Displays.FirstOrDefault(e => MatchesMarkerTarget(e, marker));
            if (targetLive != null && targetLive.Width > 0 && targetLive.Height > 0)
            {
                rescued.AddRange(RescueMonitor(targetLive));
            }
        }

        var (filteredPaths, filteredModes) = DisplayTopology.CloneKeepingIndices(liveSnapshot, keepIndices);
        bool canPersist = marker.OwnedVddActivation && hasActivePhysicalAfter;
        var (valCode, appCode, persisted) = ApplyWithOptionalPersist(filteredPaths, filteredModes, persistToDatabase: canPersist);
        long restoreMs = sw.ElapsedMilliseconds;

        if (valCode == 0 && appCode == 0 && rescueWindows)
        {
            Thread.Sleep(200);
            var afterRescue = Rescue();
            var seen = new HashSet<nint>(rescued.Select(r => r.Handle));
            foreach (var w in afterRescue)
                if (seen.Add(w.Handle))
                    rescued.Add(w);
        }

        var afterSnapshot = Query(QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS);
        bool targetStill = afterSnapshot.Displays.Any(e => e.IsActive && MatchesMarkerTarget(e, marker));
        var priAfter = afterSnapshot.Displays.FirstOrDefault(e => e.IsPrimary);

        bool ok = valCode == 0 && appCode == 0 && !targetStill && afterSnapshot.HasKnownActiveTargets &&
            afterSnapshot.Displays.Any(e => e.IsActive && !IsLikelyVirtualDisplay(e));
        var status = ok ? DisplayRestoreStatus.Restored : DisplayRestoreStatus.Failed;

        _logger?.Info("Display", $"Semantic restore ok={ok} status={status} persisted={persisted} ms={restoreMs} primaryHz={priAfter?.RefreshHz ?? 0} rescued={rescued.Count} targetStill={targetStill}");

        string message = ok
            ? (persisted ? "已安全恢复主屏并写入系统显示配置。" : "已安全恢复主屏（持久化写入已降级）。")
            : $"恢复主屏失败（validate={valCode}, apply={appCode}, targetStill={targetStill}）。";

        return new SemanticRestoreResult(
            Success: ok,
            ValidateCode: valCode,
            ApplyCode: appCode,
            RestoreMs: restoreMs,
            TargetStillActive: targetStill,
            PrimaryHzAfter: priAfter?.RefreshHz ?? 0,
            RescuedWindows: rescued,
            Message: message,
            Status: status,
            PersistedToDatabase: persisted);
    }

    private (int ValidateCode, int ApplyCode, bool Persisted) ApplyWithOptionalPersist(
        DISPLAYCONFIG_PATH_INFO[] paths,
        DISPLAYCONFIG_MODE_INFO[] modes,
        bool persistToDatabase)
    {
        var baseFlags = SET_DISPLAY_CONFIG_FLAGS.SDC_USE_SUPPLIED_DISPLAY_CONFIG | SET_DISPLAY_CONFIG_FLAGS.SDC_ALLOW_CHANGES;
        if (persistToDatabase)
        {
            var persistFlags = baseFlags | SET_DISPLAY_CONFIG_FLAGS.SDC_SAVE_TO_DATABASE;
            var (pv, pa) = Apply(paths, modes, persistFlags);
            if (pv == 0 && pa == 0)
                return (pv, pa, true);

            _logger?.Warn("Display", $"SetDisplayConfig with SDC_SAVE_TO_DATABASE failed (validate={pv}, apply={pa}); retrying without persistence.");
        }

        var (v, a) = Apply(paths, modes, baseFlags);
        return (v, a, false);
    }

    public MarkerRead TryReadRecoveryMarker() => _markerStore.TryRead();

    public void WriteRecoveryMarker(RecoveryMarker marker, RecoveryMarker expected)
        => _markerStore.WriteAtomic(marker, expected);

    private static DisplayEnableResult Blocked(MarkerRead record) =>
        new(false, false, -1, -1, null, record.Message, BlockedBy: record);

    private DisplayEnableResult? TrySaveSnapshot(RecoveryMarker marker)
    {
        try { CreateSnapshot(marker); return null; }
        catch (Exception ex)
        {
            _logger?.Warn("Display", $"Snapshot not saved ({ex.GetType().Name})");
            // No mutation took place. Keep the known ownership, never adopt a competing marker.
            return Blocked(_markerStore.TryRead()) with
            {
                SnapshotSaveFailed = true,
                Message = "显示快照保存失败，显示布局未改动。请点击「恢复主屏」重试。",
                PreExistingTargetPath = marker.OwnedVddActivation ? null : marker.TargetMonitorDevicePath
            };
        }
    }

    private static SemanticRestoreResult Failure(string message) =>
        new(false, -1, -1, 0, false, 0, [], message, DisplayRestoreStatus.Failed);

    internal static RecoveryMarker? ResolveLegacyTarget(RecoveryMarker marker, IReadOnlyList<DisplayEntry> all)
    {
        if (marker.TargetEdidMfg == 0 || marker.TargetEdidProd == 0) return null;
        var paths = all.Where(e => MatchesMarkerTarget(e, marker))
            .Select(e => e.MonitorDevicePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return paths.Length == 1 && !string.IsNullOrWhiteSpace(paths[0])
            ? marker with { TargetMonitorDevicePath = paths[0] } : null;
    }

    private RecoveryMarker? ResolveTarget(RecoveryMarker marker) =>
        string.IsNullOrWhiteSpace(marker.TargetMonitorDevicePath) ? ResolveLegacyTarget(marker, EnumerateAll()) : marker;

    public int RecoverOnly()
    {
        try
        {
            var result = RecoverStaleMarkerIfAny();
            if (result is { Success: false }) return 1;
            var remaining = _markerStore.TryRead();
            return remaining.State == MarkerState.Missing ||
                (remaining.Marker is { } owner && RecoveryMarkerStore.IsOwnerAlive(owner)) ? 0 : 1;
        }
        catch { return 1; }
    }

    public SemanticRestoreResult? RecoverStaleMarkerIfAny()
    {
        lock (_lock)
        {
            var record = _markerStore.TryRead();
            if (record.Marker is not { } marker)
                return record.State == MarkerState.Missing ? null : Failure(record.Message);
            if (RecoveryMarkerStore.IsOwnerAlive(marker)) return null;
            var target = ResolveTarget(marker);
            if (target == null) return Failure("无法唯一确认虚拟屏。");

            if (marker.SunshineManaged && marker.SunshinePid is > 0 and var pid)
            {
                try
                {
                    if (!_markerStore.TryRead().Matches(marker)) return Failure("显示恢复记录已变化。");
                    using var process = Process.GetProcessById(pid);
                    if (!process.HasExited && process.ProcessName.Equals("sunshine", StringComparison.OrdinalIgnoreCase) &&
                        (marker.PrivateSunshineStartTimeUtc == null ||
                        !ProcessJobObject.TryTerminateMatchingProcess(pid, marker.PrivateSunshineExePath,
                            marker.PrivateSunshineStartTimeUtc, null) || !process.HasExited))
                        return Failure("未能确认私有串流已停止。");
                }
                catch (ArgumentException) { /* Process already exited. */ }
            }
            return RestoreVerified(marker, target, true);
        }
    }

    private static bool MatchesMarkerTarget(DisplayEntry e, RecoveryMarker marker)
        => (!string.IsNullOrWhiteSpace(marker.TargetMonitorDevicePath) &&
            string.Equals(e.MonitorDevicePath, marker.TargetMonitorDevicePath, StringComparison.OrdinalIgnoreCase)) ||
           (string.IsNullOrWhiteSpace(marker.TargetMonitorDevicePath) &&
            e.EdidManufactureId == marker.TargetEdidMfg &&
            e.EdidProductCodeId == marker.TargetEdidProd);

    private static int IndexOfEntry(IReadOnlyList<DisplayEntry> list, DisplayEntry item)
    {
        for (int i = 0; i < list.Count; i++)
            if (ReferenceEquals(list[i], item)) return i;
        return -1;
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
