using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Devices.Display;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;

namespace SideSpan.Core.Display;

/// <summary>
/// Atomic single-query snapshot of DisplayConfig paths, modes, and parsed entries.
/// Eliminates index-alignment hazards caused by calling QueryDisplayConfig twice.
/// </summary>
internal sealed record DisplaySnapshot(
    IReadOnlyList<DisplayEntry> Displays,
    DISPLAYCONFIG_PATH_INFO[] Paths,
    DISPLAYCONFIG_MODE_INFO[] Modes)
{
    // GetTargetName failure leaves an active path with no usable identity.
    // An inactive candidate from QDC_ALL_PATHS is not evidence of a lost screen.
    public bool HasKnownActiveTargets => Displays.Any(e => e.IsActive) &&
        Displays.All(e => !e.IsActive || !string.IsNullOrWhiteSpace(e.MonitorDevicePath));
}

/// <summary>
/// Thin, safe wrapper around Windows DisplayConfig APIs.
/// Identifies displays strictly via MonitorDevicePath / EDID (never hardcoded GDI names like DISPLAY19).
/// </summary>
public static unsafe class DisplayTopology
{
    public const uint InvalidModeIndex = 0xFFFFFFFF;
    public const uint PathActiveFlag = 0x00000001;

    internal static (DISPLAYCONFIG_PATH_INFO[] Paths, DISPLAYCONFIG_MODE_INFO[] Modes) QueryRaw(
        QUERY_DISPLAY_CONFIG_FLAGS flags)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            uint pathCount = 0, modeCount = 0;
            WIN32_ERROR err = PInvoke.GetDisplayConfigBufferSizes(flags, out pathCount, out modeCount);
            if (err != WIN32_ERROR.ERROR_SUCCESS)
                throw new InvalidOperationException($"GetDisplayConfigBufferSizes({flags}) failed: {err} (0x{(uint)err:X})");

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

            fixed (DISPLAYCONFIG_PATH_INFO* pPaths = paths)
            fixed (DISPLAYCONFIG_MODE_INFO* pModes = modes)
            {
                err = PInvoke.QueryDisplayConfig(flags, &pathCount, pPaths, &modeCount, pModes, null);
            }

            if (err == WIN32_ERROR.ERROR_SUCCESS)
            {
                Array.Resize(ref paths, (int)pathCount);
                Array.Resize(ref modes, (int)modeCount);
                return (paths, modes);
            }

            if (err != WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER)
                throw new InvalidOperationException($"QueryDisplayConfig({flags}) failed: {err} (0x{(uint)err:X})");
        }

        throw new InvalidOperationException("QueryDisplayConfig repeatedly returned ERROR_INSUFFICIENT_BUFFER.");
    }

    internal static DisplaySnapshot QuerySnapshot(QUERY_DISPLAY_CONFIG_FLAGS flags)
    {
        var (paths, modes) = QueryRaw(flags);
        var dpiMap = QueryMonitorDpiByGdiName();
        var result = new List<DisplayEntry>(paths.Length);

        for (int i = 0; i < paths.Length; i++)
        {
            ref readonly var p = ref paths[i];
            string adapterPath = GetAdapterName(p.targetInfo.adapterId);
            var targetInfo = GetTargetName(p.targetInfo.adapterId, p.targetInfo.id);
            string sourceGdi = GetSourceGdiName(p.sourceInfo.adapterId, p.sourceInfo.id);

            uint width = 0, height = 0;
            int posX = 0, posY = 0;
            bool isPrimary = false;
            uint srcIdx = p.sourceInfo.Anonymous.modeInfoIdx;
            if (srcIdx != InvalidModeIndex && srcIdx < modes.Length &&
                modes[srcIdx].infoType == DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)
            {
                var sm = modes[srcIdx].Anonymous.sourceMode;
                width = sm.width;
                height = sm.height;
                posX = sm.position.x;
                posY = sm.position.y;
                isPrimary = posX == 0 && posY == 0;
            }

            double hz = p.targetInfo.refreshRate.Denominator > 0
                ? (double)p.targetInfo.refreshRate.Numerator / p.targetInfo.refreshRate.Denominator
                : 0;

            dpiMap.TryGetValue(sourceGdi, out var dpi);

            result.Add(new DisplayEntry(
                PathIndex: i,
                IsActive: (p.flags & PathActiveFlag) != 0,
                TargetAvailable: p.targetInfo.targetAvailable,
                SourceGdiName: sourceGdi,
                AdapterDevicePath: adapterPath,
                MonitorDevicePath: targetInfo.MonitorDevicePath,
                FriendlyName: targetInfo.FriendlyName,
                EdidManufactureId: targetInfo.EdidManufactureId,
                EdidProductCodeId: targetInfo.EdidProductCodeId,
                SourceId: p.sourceInfo.id,
                TargetId: p.targetInfo.id,
                AdapterLuidLow: p.targetInfo.adapterId.LowPart,
                AdapterLuidHigh: p.targetInfo.adapterId.HighPart,
                SourceModeInfoIdx: srcIdx,
                TargetModeInfoIdx: p.targetInfo.Anonymous.modeInfoIdx,
                Width: width,
                Height: height,
                PositionX: posX,
                PositionY: posY,
                RefreshHz: Math.Round(hz, 3),
                Rotation: (uint)p.targetInfo.rotation,
                Scaling: (uint)p.targetInfo.scaling,
                Flags: p.flags,
                OutputTechnology: (uint)p.targetInfo.outputTechnology,
                IsPrimary: isPrimary && (p.flags & PathActiveFlag) != 0,
                DpiX: dpi.DpiX,
                DpiY: dpi.DpiY));
        }

        return new DisplaySnapshot(result, paths, modes);
    }

    internal static (DISPLAYCONFIG_PATH_INFO[] Paths, DISPLAYCONFIG_MODE_INFO[] Modes) CloneKeepingIndices(
        DisplaySnapshot snapshot,
        IEnumerable<int> keepIndices)
    {
        var newPaths = new List<DISPLAYCONFIG_PATH_INFO>();
        var newModes = new List<DISPLAYCONFIG_MODE_INFO>();
        var modeRemap = new Dictionary<uint, uint>();

        uint RemapMode(uint origIdx)
        {
            if (origIdx == InvalidModeIndex || origIdx >= snapshot.Modes.Length)
                return InvalidModeIndex;
            if (modeRemap.TryGetValue(origIdx, out uint mapped))
                return mapped;
            uint next = (uint)newModes.Count;
            newModes.Add(snapshot.Modes[origIdx]);
            modeRemap[origIdx] = next;
            return next;
        }

        foreach (int idx in keepIndices)
        {
            if (idx < 0 || idx >= snapshot.Paths.Length)
                continue;
            var p = snapshot.Paths[idx];
            p.sourceInfo.Anonymous.modeInfoIdx = RemapMode(p.sourceInfo.Anonymous.modeInfoIdx);
            p.targetInfo.Anonymous.modeInfoIdx = RemapMode(p.targetInfo.Anonymous.modeInfoIdx);
            newPaths.Add(p);
        }

        return (newPaths.ToArray(), newModes.ToArray());
    }

    public static List<DisplayEntry> Enumerate(bool activeOnly)
        => EnumerateRaw(activeOnly ? QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS : QUERY_DISPLAY_CONFIG_FLAGS.QDC_ALL_PATHS);

    internal static List<DisplayEntry> EnumerateRaw(QUERY_DISPLAY_CONFIG_FLAGS flags)
        => QuerySnapshot(flags).Displays.ToList();

    internal static (int ValidateCode, int ApplyCode) ValidateAndApply(
        DISPLAYCONFIG_PATH_INFO[] paths,
        DISPLAYCONFIG_MODE_INFO[] modes,
        SET_DISPLAY_CONFIG_FLAGS baseFlags,
        bool apply)
    {
        var validateFlags = baseFlags | SET_DISPLAY_CONFIG_FLAGS.SDC_VALIDATE;
        int validateCode;
        fixed (DISPLAYCONFIG_PATH_INFO* pPaths = paths)
        fixed (DISPLAYCONFIG_MODE_INFO* pModes = modes)
        {
            validateCode = PInvoke.SetDisplayConfig(
                (uint)paths.Length, pPaths,
                (uint)modes.Length, modes.Length > 0 ? pModes : null,
                validateFlags);
        }

        if (validateCode != 0 || !apply)
            return (validateCode, -1);

        var applyFlags = baseFlags | SET_DISPLAY_CONFIG_FLAGS.SDC_APPLY;
        int applyCode;
        fixed (DISPLAYCONFIG_PATH_INFO* pPaths = paths)
        fixed (DISPLAYCONFIG_MODE_INFO* pModes = modes)
        {
            applyCode = PInvoke.SetDisplayConfig(
                (uint)paths.Length, pPaths,
                (uint)modes.Length, modes.Length > 0 ? pModes : null,
                applyFlags);
        }

        return (validateCode, applyCode);
    }

    internal static DisplayEntry? SelectTargetCandidate(DISPLAYCONFIG_PATH_INFO[] basePaths,
        DisplaySnapshot allSnapshot, Func<DisplayEntry, bool> matchTarget)
    {
        var usedAdapterSources = new HashSet<(long, int, uint)>(
            basePaths.Select(p => ((long)p.sourceInfo.adapterId.LowPart, p.sourceInfo.adapterId.HighPart, p.sourceInfo.id)));

        return allSnapshot.Displays
            .Where(matchTarget)
            .OrderByDescending(c => c.IsActive)
            .ThenByDescending(c => c.TargetAvailable)
            .ThenBy(c => usedAdapterSources.Contains((c.AdapterLuidLow, c.AdapterLuidHigh, c.SourceId)) ? 1 : 0)
            .FirstOrDefault();
    }

    internal static (DISPLAYCONFIG_PATH_INFO[] Paths, DISPLAYCONFIG_MODE_INFO[] Modes, DisplayEntry TargetEntry)
        BuildExtendTopologyWithTargetMode(
            DISPLAYCONFIG_PATH_INFO[] basePaths,
            DISPLAYCONFIG_MODE_INFO[] baseModes,
            DisplaySnapshot allSnapshot,
            Func<DisplayEntry, bool> matchTarget,
            string side,
            uint width,
            uint height,
            uint hz, DisplayModeSnapshot? original = null)
    {
        var target = SelectTargetCandidate(basePaths, allSnapshot, matchTarget)
            ?? throw new InvalidOperationException("No display path matched the target virtual display criteria.");

        int minX = 0, maxX = 0, primaryY = 0;
        bool hasAny = false;
        foreach (var bp in basePaths)
        {
            uint sIdx = bp.sourceInfo.Anonymous.modeInfoIdx;
            if (sIdx != InvalidModeIndex && sIdx < baseModes.Length &&
                baseModes[sIdx].infoType == DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)
            {
                var sm = baseModes[sIdx].Anonymous.sourceMode;
                int left = sm.position.x;
                int right = sm.position.x + (int)sm.width;
                if (!hasAny) { minX = left; maxX = right; primaryY = sm.position.y; hasAny = true; }
                else { if (left < minX) minX = left; if (right > maxX) maxX = right; }
            }
        }
        int posX = string.Equals(side, "left", StringComparison.OrdinalIgnoreCase) ? minX - (int)width : maxX;

        var newPaths = new List<DISPLAYCONFIG_PATH_INFO>(basePaths);
        var newModes = new List<DISPLAYCONFIG_MODE_INFO>(baseModes);
        var path = allSnapshot.Paths[target.PathIndex];
        path.flags = PathActiveFlag;
        path.targetInfo.scaling = (DISPLAYCONFIG_SCALING)(original?.Scaling ?? (uint)DISPLAYCONFIG_SCALING.DISPLAYCONFIG_SCALING_IDENTITY);
        path.targetInfo.rotation = (DISPLAYCONFIG_ROTATION)(original?.Rotation ?? (uint)DISPLAYCONFIG_ROTATION.DISPLAYCONFIG_ROTATION_IDENTITY);
        var rate = original == null ? new DISPLAYCONFIG_RATIONAL { Numerator = hz, Denominator = 1 }
            : new DISPLAYCONFIG_RATIONAL { Numerator = (uint)Math.Round(original.RefreshHz * 1000), Denominator = 1000 };
        path.targetInfo.refreshRate = rate;
        path.targetInfo.scanLineOrdering = DISPLAYCONFIG_SCANLINE_ORDERING.DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE;

        uint srcIdx = (uint)newModes.Count;
        newModes.Add(new DISPLAYCONFIG_MODE_INFO
        {
            infoType = DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE,
            id = path.sourceInfo.id,
            adapterId = path.sourceInfo.adapterId,
            Anonymous = new DISPLAYCONFIG_MODE_INFO._Anonymous_e__Union
            {
                sourceMode = new DISPLAYCONFIG_SOURCE_MODE
                {
                    width = width,
                    height = height,
                    pixelFormat = DISPLAYCONFIG_PIXELFORMAT.DISPLAYCONFIG_PIXELFORMAT_32BPP,
                    position = new POINTL { x = original?.PositionX ?? posX, y = original?.PositionY ?? primaryY }
                }
            }
        });

        uint tgtIdx = (uint)newModes.Count;
        ulong pixelRate = (ulong)width * height * rate.Numerator / rate.Denominator;
        newModes.Add(new DISPLAYCONFIG_MODE_INFO
        {
            infoType = DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_TARGET,
            id = path.targetInfo.id,
            adapterId = path.targetInfo.adapterId,
            Anonymous = new DISPLAYCONFIG_MODE_INFO._Anonymous_e__Union
            {
                targetMode = new DISPLAYCONFIG_TARGET_MODE
                {
                    targetVideoSignalInfo = new DISPLAYCONFIG_VIDEO_SIGNAL_INFO
                    {
                        pixelRate = pixelRate,
                        hSyncFreq = new DISPLAYCONFIG_RATIONAL { Numerator = height * rate.Numerator, Denominator = rate.Denominator },
                        vSyncFreq = rate,
                        activeSize = new DISPLAYCONFIG_2DREGION { cx = width, cy = height },
                        totalSize = new DISPLAYCONFIG_2DREGION { cx = width, cy = height },
                        scanLineOrdering = DISPLAYCONFIG_SCANLINE_ORDERING.DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE
                    }
                }
            }
        });

        path.sourceInfo.Anonymous.modeInfoIdx = srcIdx;
        path.targetInfo.Anonymous.modeInfoIdx = tgtIdx;
        newPaths.Add(path);
        return (newPaths.ToArray(), newModes.ToArray(), target);
    }

    public static void TryEnablePerMonitorDpiAwareness()
    {
        // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 == (DPI_AWARENESS_CONTEXT)-4
        _ = PInvoke.SetProcessDpiAwarenessContext((DPI_AWARENESS_CONTEXT)(nint)(-4));
    }

    private static (string MonitorDevicePath, string FriendlyName, ushort EdidManufactureId, ushort EdidProductCodeId)
        GetTargetName(LUID adapterId, uint targetId)
    {
        DISPLAYCONFIG_TARGET_DEVICE_NAME info = default;
        info.header.type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
        info.header.size = (uint)sizeof(DISPLAYCONFIG_TARGET_DEVICE_NAME);
        info.header.adapterId = adapterId;
        info.header.id = targetId;

        int rc = PInvoke.DisplayConfigGetDeviceInfo(&info.header);
        if (rc != 0)
            return ("", "", 0, 0);

        return (
            info.monitorDevicePath.ToString(),
            info.monitorFriendlyDeviceName.ToString(),
            info.edidManufactureId,
            info.edidProductCodeId);
    }

    private static string GetSourceGdiName(LUID adapterId, uint sourceId)
    {
        DISPLAYCONFIG_SOURCE_DEVICE_NAME info = default;
        info.header.type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
        info.header.size = (uint)sizeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME);
        info.header.adapterId = adapterId;
        info.header.id = sourceId;

        return PInvoke.DisplayConfigGetDeviceInfo(&info.header) == 0
            ? info.viewGdiDeviceName.ToString()
            : "";
    }

    private static string GetAdapterName(LUID adapterId)
    {
        DISPLAYCONFIG_ADAPTER_NAME info = default;
        info.header.type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME;
        info.header.size = (uint)sizeof(DISPLAYCONFIG_ADAPTER_NAME);
        info.header.adapterId = adapterId;

        return PInvoke.DisplayConfigGetDeviceInfo(&info.header) == 0
            ? info.adapterDevicePath.ToString()
            : "";
    }

    private static Dictionary<string, (uint DpiX, uint DpiY)> QueryMonitorDpiByGdiName()
    {
        var map = new Dictionary<string, (uint, uint)>(StringComparer.OrdinalIgnoreCase);
        var state = GCHandle.Alloc(map);
        try
        {
            PInvoke.EnumDisplayMonitors(default, (RECT*)null, &Callback, (LPARAM)GCHandle.ToIntPtr(state));
        }
        finally
        {
            state.Free();
        }
        return map;

        [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
        static BOOL Callback(HMONITOR hMonitor, HDC hdc, RECT* lprcMonitor, LPARAM dwData)
        {
            var dict = (Dictionary<string, (uint, uint)>)GCHandle.FromIntPtr((nint)dwData).Target!;
            MONITORINFOEXW mi = default;
            mi.monitorInfo.cbSize = (uint)sizeof(MONITORINFOEXW);
            if (PInvoke.GetMonitorInfo(hMonitor, (MONITORINFO*)&mi))
            {
                string name = mi.szDevice.ToString();
                if (PInvoke.GetDpiForMonitor(hMonitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out uint dx, out uint dy).Succeeded)
                    dict[name] = (dx, dy);
            }
            return true;
        }
    }
}
