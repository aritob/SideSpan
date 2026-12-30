using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace SideSpan.Core.Display;

/// <summary>
/// Rescues top-level user windows stranded outside active monitor work areas after virtual display teardown.
/// Uses DWMWA_EXTENDED_FRAME_BOUNDS to avoid Win11 shadow/border false positives and guards minimized windows.
/// </summary>
public static unsafe class WindowRescuer
{
    private sealed class MonitorCollector
    {
        public List<RECT> WorkAreas { get; } = [];
        public RECT PrimaryWorkArea { get; set; }
        public bool HasPrimary { get; set; }
    }

    private sealed class RescueContext
    {
        public required List<RECT> ActiveWorkAreas { get; init; }
        public required RECT PrimaryWorkArea { get; init; }
        public RECT? TargetMonitorRect { get; init; }
        public required bool DryRun { get; init; }
        public required nint ShellWindow { get; init; }
        public required nint DesktopWindow { get; init; }
        public List<RescuedWindow> Rescued { get; } = [];
    }

    public static List<RescuedWindow> RescueWindowsOnMonitorRect(
        int left, int top, int right, int bottom, bool dryRun = false)
        => RescueCore(targetRect: new RECT { left = left, top = top, right = right, bottom = bottom }, dryRun);

    public static List<RescuedWindow> RescueOffscreenWindows(bool dryRun = false)
        => RescueCore(targetRect: null, dryRun);

    private static List<RescuedWindow> RescueCore(RECT? targetRect, bool dryRun)
    {
        var monHandle = GCHandle.Alloc(new MonitorCollector());
        MonitorCollector collector;
        try
        {
            PInvoke.EnumDisplayMonitors(default, (RECT*)null, &CollectMonitor, (LPARAM)GCHandle.ToIntPtr(monHandle));
            collector = (MonitorCollector)monHandle.Target!;
        }
        finally
        {
            monHandle.Free();
        }

        if (collector.WorkAreas.Count == 0)
            return [];

        var ctx = new RescueContext
        {
            ActiveWorkAreas = collector.WorkAreas,
            PrimaryWorkArea = collector.HasPrimary ? collector.PrimaryWorkArea : collector.WorkAreas[0],
            TargetMonitorRect = targetRect,
            DryRun = dryRun,
            ShellWindow = PInvoke.GetShellWindow(),
            DesktopWindow = PInvoke.GetDesktopWindow()
        };

        var ctxHandle = GCHandle.Alloc(ctx);
        try
        {
            PInvoke.EnumWindows(&RescueCallback, (LPARAM)GCHandle.ToIntPtr(ctxHandle));
        }
        finally
        {
            ctxHandle.Free();
        }

        return ctx.Rescued;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static BOOL CollectMonitor(HMONITOR hMonitor, HDC hdc, RECT* lprcMonitor, LPARAM dwData)
    {
        var collector = (MonitorCollector)GCHandle.FromIntPtr((nint)dwData).Target!;
        MONITORINFO mi = default;
        mi.cbSize = (uint)sizeof(MONITORINFO);
        if (PInvoke.GetMonitorInfo(hMonitor, &mi))
        {
            collector.WorkAreas.Add(mi.rcWork);
            if ((mi.dwFlags & 1 /* MONITORINFOF_PRIMARY */) != 0)
            {
                collector.PrimaryWorkArea = mi.rcWork;
                collector.HasPrimary = true;
            }
        }
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static BOOL RescueCallback(HWND hwnd, LPARAM dwData)
    {
        var ctx = (RescueContext)GCHandle.FromIntPtr((nint)dwData).Target!;
        if ((nint)hwnd == ctx.ShellWindow || (nint)hwnd == ctx.DesktopWindow)
            return true;

        if (!PInvoke.IsWindowVisible(hwnd))
            return true;

        int cloaked = 0;
        if (PInvoke.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(int)).Succeeded && cloaked != 0)
            return true;

        int exStyle = PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        if ((exStyle & (int)WINDOW_EX_STYLE.WS_EX_TOOLWINDOW) != 0)
            return true;

        int titleLen = PInvoke.GetWindowTextLength(hwnd);
        if (titleLen <= 0)
            return true;

        bool isIconic = PInvoke.IsIconic(hwnd);
        RECT rect;
        string rectSource;

        if (isIconic)
        {
            WINDOWPLACEMENT wp = default;
            wp.length = (uint)sizeof(WINDOWPLACEMENT);
            if (!PInvoke.GetWindowPlacement(hwnd, &wp))
                return true;

            rect = wp.rcNormalPosition;
            rectSource = "rcNormalPosition";

            if (ctx.TargetMonitorRect.HasValue)
            {
                if (!OverlapsRect(rect, ctx.TargetMonitorRect.Value))
                    return true;
            }
            else if (IsVisibleOnAnyWorkArea(rect, ctx.ActiveWorkAreas))
            {
                return true;
            }
        }
        else
        {
            if (PInvoke.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &rect, (uint)sizeof(RECT)).Succeeded)
                rectSource = "DWMWA_EXTENDED_FRAME_BOUNDS";
            else if (PInvoke.GetWindowRect(hwnd, out rect))
                rectSource = "GetWindowRect";
            else
                return true;

            if (ctx.TargetMonitorRect.HasValue)
            {
                if (!OverlapsRect(rect, ctx.TargetMonitorRect.Value))
                    return true;
            }
            else if (IsVisibleOnAnyWorkArea(rect, ctx.ActiveWorkAreas))
            {
                return true;
            }
        }

        int width = rect.right - rect.left;
        int height = rect.bottom - rect.top;
        if (width < 40 || height < 40)
            return true;

        string title = ReadWindowText(hwnd, titleLen);
        string className = ReadClassName(hwnd);
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return true;

        var pwa = ctx.PrimaryWorkArea;
        int pWidth = pwa.right - pwa.left;
        int pHeight = pwa.bottom - pwa.top;
        int targetW = Math.Min(width, Math.Max(300, pWidth - 80));
        int targetH = Math.Min(height, Math.Max(200, pHeight - 80));
        int newX = pwa.left + 40;
        int newY = pwa.top + 40;

        if (!ctx.DryRun)
        {
            if (isIconic)
            {
                WINDOWPLACEMENT wp = default;
                wp.length = (uint)sizeof(WINDOWPLACEMENT);
                if (PInvoke.GetWindowPlacement(hwnd, &wp))
                {
                    wp.rcNormalPosition = new RECT { left = newX, top = newY, right = newX + targetW, bottom = newY + targetH };
                    PInvoke.SetWindowPlacement(hwnd, &wp);
                }
            }
            else
            {
                PInvoke.SetWindowPos(
                    hwnd,
                    default,
                    newX, newY, targetW, targetH,
                    SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_ASYNCWINDOWPOS);
            }
        }

        ctx.Rescued.Add(new RescuedWindow((nint)hwnd, title, className, rect.left, rect.top, newX, newY, isIconic, rectSource));
        return true;
    }

    private static bool OverlapsRect(RECT rect, RECT target)
    {
        int ix = Math.Min(rect.right, target.right) - Math.Max(rect.left, target.left);
        int iy = Math.Min(rect.bottom, target.bottom) - Math.Max(rect.top, target.top);
        return ix >= 48 && iy >= 32;
    }

    private static bool IsVisibleOnAnyWorkArea(RECT rect, List<RECT> workAreas)
    {
        foreach (var wa in workAreas)
        {
            if (OverlapsRect(rect, wa))
                return true;
        }
        return false;
    }

    private static string ReadWindowText(HWND hwnd, int maxLen)
    {
        char* buf = stackalloc char[Math.Min(maxLen + 1, 256)];
        int n = PInvoke.GetWindowText(hwnd, buf, Math.Min(maxLen + 1, 256));
        return n > 0 ? new string(buf, 0, n) : "";
    }

    private static string ReadClassName(HWND hwnd)
    {
        char* buf = stackalloc char[128];
        int n = PInvoke.GetClassName(hwnd, buf, 128);
        return n > 0 ? new string(buf, 0, n) : "";
    }
}
