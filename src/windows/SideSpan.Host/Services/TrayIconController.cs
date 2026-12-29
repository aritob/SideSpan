using System.Runtime.InteropServices;

namespace SideSpan.Host.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIconW tray host (zero WinForms dependency).
/// Dispatches left-click/double-click to restore the main window and right-click to open the native WinUI 3 TrayMenuWindow.
/// </summary>
public sealed class TrayIconController : IDisposable
{
    private const uint WM_USER = 0x0400;
    private const uint WM_TRAY = WM_USER + 201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const uint LR_DEFAULTSIZE = 0x0040;

    private readonly nint _hwnd;
    private readonly nint _hIcon;
    private readonly WndProcDelegate _wndProc;
    private readonly Action _onShowWindow;
    private readonly Action<int, int> _onShowMenu;
    private readonly ushort _classAtom;
    private bool _disposed;
    private bool _tipShown;
    private bool _iconAdded;

    public TrayIconController(string iconPath, Action onShowWindow, Action<int, int> onShowMenu)
    {
        _onShowWindow = onShowWindow;
        _onShowMenu = onShowMenu;
        _wndProc = WndProc;

        string className = $"SideSpanTrayMsgWnd_{Environment.ProcessId}_{Guid.NewGuid():N}";
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = className
        };
        _classAtom = RegisterClassExW(ref wc);
        _hwnd = CreateWindowExW(0, className, "SideSpanTrayHost", 0, 0, 0, 0, 0, new nint(-3), 0, wc.hInstance, 0); // HWND_MESSAGE

        _hIcon = File.Exists(iconPath)
            ? LoadImageW(0, iconPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE)
            : 0;

        var data = CreateBaseData("SideSpan — 等待 Mac 连接");
        _iconAdded = Shell_NotifyIconW(NIM_ADD, ref data);
    }

    public void UpdateStatus(string statusText)
    {
        if (_disposed || !_iconAdded) return;
        string tip = $"SideSpan — {statusText}";
        if (tip.Length > 120) tip = tip[..120];
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_TIP,
            szTip = tip
        };
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public void ShowHiddenToTrayTipOnce()
    {
        if (_tipShown) return;
        _tipShown = true;
        ShowBalloon("SideSpan 仍在后台运行", "点击托盘图标可重新打开，右键可一键恢复主屏或退出。");
    }

    public void ShowBalloon(string title, string text)
    {
        if (_disposed || !_iconAdded) return;
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_INFO,
            szInfoTitle = title.Length > 60 ? title[..60] : title,
            szInfo = text.Length > 250 ? text[..250] : text,
            dwInfoFlags = 1 // NIIF_INFO
        };
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private NOTIFYICONDATAW CreateBaseData(string tip) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAY,
        hIcon = _hIcon,
        szTip = tip
    };

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_TRAY)
        {
            uint ev = (uint)(lParam.ToInt64() & 0xFFFF);
            if (ev == WM_LBUTTONUP || ev == WM_LBUTTONDBLCLK)
            {
                _onShowWindow();
                return 0;
            }
            if (ev == WM_RBUTTONUP || ev == WM_CONTEXTMENU)
            {
                GetCursorPos(out POINT pt);
                _onShowMenu(pt.X, pt.Y);
                return 0;
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_iconAdded)
        {
            var data = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = 1
            };
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _iconAdded = false;
        }
        if (_hIcon != 0) DestroyIcon(_hIcon);
        if (_hwnd != 0) DestroyWindow(_hwnd);
        if (_classAtom != 0) UnregisterClassW((nint)_classAtom, GetModuleHandleW(null));
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(nint atom, nint hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProcW(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);
}
