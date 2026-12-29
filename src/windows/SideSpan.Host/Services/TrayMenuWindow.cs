using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Graphics;

namespace SideSpan.Host.Services;

/// <summary>
/// Invisible 1x1 owner window presenting a native WinUI 3 MenuFlyout for the system tray
/// (authentic Win11 rounded acrylic menu synchronized with current light/dark theme).
/// </summary>
public sealed class TrayMenuWindow : Window
{
    private readonly Grid _anchor = new()
    {
        Width = 1,
        Height = 1,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top
    };

    private MenuFlyout? _menu;
    private bool _anchorReady;
    private (int x, int y, string status)? _pendingShow;
    private readonly Action _onOpenWindow;
    private readonly Action _onRestorePrimary;
    private readonly Action _onOpenInstallMac;
    private readonly Action _onExit;

    public TrayMenuWindow(Action onOpenWindow, Action onRestorePrimary, Action onOpenInstallMac, Action onExit)
    {
        _onOpenWindow = onOpenWindow;
        _onRestorePrimary = onRestorePrimary;
        _onOpenInstallMac = onOpenInstallMac;
        _onExit = onExit;

        Content = _anchor;
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.SetBorderAndTitleBar(false, false);
            p.IsAlwaysOnTop = true;
            p.IsResizable = false;
        }
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        nint ex = GetWindowLongPtr(hwnd, -20);
        SetWindowLongPtr(hwnd, -20, ex | (nint)(0x00080000 | 0x00000080 | 0x00000008)); // LAYERED | TOOLWINDOW | TOPMOST
        SetLayeredWindowAttributes(hwnd, 0, 0, 0x00000002); // LWA_ALPHA
        AppWindow.MoveAndResize(new RectInt32(0, 0, 1, 1));

        _anchor.Loaded += (_, _) =>
        {
            _anchorReady = true;
            if (_pendingShow is { } req)
            {
                _pendingShow = null;
                ShowAt(req.x, req.y, req.status);
            }
        };
    }

    public void ApplyTheme(string theme)
    {
        if (Content is FrameworkElement fe)
        {
            fe.RequestedTheme = theme switch
            {
                "dark" => ElementTheme.Dark,
                "light" => ElementTheme.Light,
                _ => ElementTheme.Default
            };
        }
    }

    public void ShowAt(int screenX, int screenY, string statusText)
    {
        if (!_anchorReady)
        {
            _pendingShow = (screenX, screenY, statusText);
            return;
        }

        _menu?.Hide();
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        SetWindowPos(hwnd, new nint(-1), screenX, screenY, 1, 1, 0x0040); // HWND_TOPMOST | SWP_SHOWWINDOW
        Activate();
        SetForegroundWindow(hwnd);

        var flyout = BuildMenu(statusText, _onOpenWindow, _onRestorePrimary, _onOpenInstallMac, _onExit);
        _menu = flyout;
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_menu, flyout))
                _menu = null;
        };
        flyout.ShowAt(_anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
    }

    public static MenuFlyout BuildMenu(
        string statusText,
        Action onOpenWindow,
        Action onRestorePrimary,
        Action onOpenInstallMac,
        Action onExit)
    {
        var flyout = new MenuFlyout();
        flyout.Items.Add(new MenuFlyoutItem { Text = $"状态：{statusText}", IsEnabled = false });
        flyout.Items.Add(new MenuFlyoutSeparator());

        var openItem = new MenuFlyoutItem { Text = "打开主窗口" };
        openItem.Click += (_, _) => onOpenWindow();
        flyout.Items.Add(openItem);

        var restoreItem = new MenuFlyoutItem { Text = "恢复主屏" };
        restoreItem.Click += (_, _) => onRestorePrimary();
        flyout.Items.Add(restoreItem);

        var installItem = new MenuFlyoutItem { Text = "安装 Mac 端" };
        installItem.Click += (_, _) => onOpenInstallMac();
        flyout.Items.Add(installItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var exitItem = new MenuFlyoutItem { Text = "彻底退出" };
        exitItem.Click += (_, _) => onExit();
        flyout.Items.Add(exitItem);

        return flyout;
    }

    public void Dismiss() => _menu?.Hide();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint hwndInsertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint colorKey, byte alpha, uint flags);
}
