using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SideSpan.Host.ViewModels;
using SideSpan.Host.Views;
using Windows.Graphics;
using Windows.UI;

namespace SideSpan.Host;

public sealed partial class MainWindow : Window
{
    private readonly HostUiState _state;
    private readonly HomeView _homeView;
    private readonly GeneralView _generalView;
    private readonly DiagnosticsView _diagnosticsView;
    private readonly InstallMacView _installView;
    private readonly AboutView _aboutView;
    private readonly Action _onHideToTray;
    private readonly Action? _onSystemEndSession;
    private WndProcDelegate? _wndProcDelegate;
    private nint _prevWndProc;
    private bool _forceClose;

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

    public MainWindow(
        HostUiState state,
        Action onHideToTray,
        Func<Task> onExitRequested,
        Func<bool, Task> onUninstallRequested,
        Action? onSystemEndSession = null)
    {
        _state = state;
        _onHideToTray = onHideToTray;
        _onSystemEndSession = onSystemEndSession;

        InitializeComponent();

        _homeView = new HomeView(_state);
        _generalView = new GeneralView(_state) { Visibility = Visibility.Collapsed };
        _diagnosticsView = new DiagnosticsView(_state, onExitRequested) { Visibility = Visibility.Collapsed };
        _installView = new InstallMacView(_state) { Visibility = Visibility.Collapsed };
        _aboutView = new AboutView(_state, onUninstallRequested) { Visibility = Visibility.Collapsed };

        Pages.Children.Add(_homeView);
        Pages.Children.Add(_generalView);
        Pages.Children.Add(_diagnosticsView);
        Pages.Children.Add(_installView);
        Pages.Children.Add(_aboutView);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        RootGrid.ActualThemeChanged += (_, _) => UpdateTitleBarTheme();
        RootGrid.Loaded += (_, _) => UpdateTitleBarTheme();
        Navigation.SelectedItem = ConnectTab;

        ConfigureWindowFrame();
        ApplyTheme(_state.ThemePreference);

        AppWindow.Closing += (_, args) =>
        {
            if (_forceClose) return;
            args.Cancel = true;
            _onHideToTray();
        };
    }

    public nint Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private void ConfigureWindowFrame()
    {
        try
        {
            nint hwnd = Hwnd;
            _installView.SetOwnerWindowHandle(hwnd);
            _diagnosticsView.SetOwnerWindowHandle(hwnd);

            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            double scale = Math.Max(1.0, GetDpiForWindow(hwnd) / 96.0);
            int margin = (int)(32 * scale);
            int w = Math.Min((int)(1080 * scale), Math.Max(320, area.Width - margin));
            int h = Math.Min((int)(780 * scale), Math.Max(320, area.Height - margin));
            if (AppWindow.Presenter is OverlappedPresenter p)
            {
                p.PreferredMinimumWidth = Math.Min((int)(820 * scale), w);
                p.PreferredMinimumHeight = Math.Min((int)(560 * scale), h);
            }
            AppWindow.Resize(new SizeInt32(w, h));
            AppWindow.Move(new PointInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2));

            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SideSpan.ico");
            if (File.Exists(iconPath))
                AppWindow.SetIcon(iconPath);

            AppWindow.Changed += (_, _) => UpdateTitleBarInset();
            InstallEndSessionSubclass(hwnd);
        }
        catch { }
    }

    private void InstallEndSessionSubclass(nint hwnd)
    {
        if (_onSystemEndSession == null || _wndProcDelegate != null)
            return;

        _wndProcDelegate = (hWnd, msg, wParam, lParam) =>
        {
            const uint WM_QUERYENDSESSION = 0x0011;
            const uint WM_ENDSESSION = 0x0016;
            if (msg == WM_QUERYENDSESSION)
            {
                return 1; // Allow shutdown to proceed
            }
            if (msg == WM_ENDSESSION)
            {
                if (wParam != 0) _onSystemEndSession.Invoke();
                else _state.Logger.Info("App", "System shutdown or logoff cancelled.");
                return 0;
            }
            return CallWindowProc(_prevWndProc, hWnd, msg, wParam, lParam);
        };

        nint newProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
        _prevWndProc = SetWindowLongPtr(hwnd, -4 /* GWLP_WNDPROC */, newProc);
    }

    public void SelectTab(string tag)
    {
        Navigation.SelectedItem = tag switch
        {
            "general" => GeneralTab,
            "diagnostics" => DiagnosticsTab,
            "install" => InstallMacTab,
            "about" => AboutTab,
            _ => ConnectTab
        };
    }

    public void ApplyTheme(string theme)
    {
        RootGrid.RequestedTheme = theme switch
        {
            "dark" => ElementTheme.Dark,
            "light" => ElementTheme.Light,
            _ => ElementTheme.Default
        };
        _generalView.SyncThemeCombo(theme);
        UpdateTitleBarTheme();
    }

    public void ApplyPreviewData()
    {
        _state.ApplyPreviewSnapshot();
        _homeView.LoadFromState();
        _generalView.LoadFromState();
        _diagnosticsView.ApplySnapshot(_state.CurrentSnapshot());
        _installView.ApplyPreviewData();
    }

    public void ShowFromTray()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized)
                p.Restore();
            AppWindow.Show();
            Activate();
        }
        catch { }
    }

    public void HideToTray()
    {
        try { AppWindow.Hide(); } catch { }
    }

    public void ForceClose()
    {
        _installView.StopServerIfRunning();
        if (_prevWndProc != 0)
        {
            try { SetWindowLongPtr(Hwnd, -4 /* GWLP_WNDPROC */, _prevWndProc); } catch { }
            _prevWndProc = 0;
        }
        _forceClose = true;
        Close();
    }

    public async Task<bool> VerifySelfTestAsync()
    {
        await Task.Delay(300);
        if (Navigation.PaneDisplayMode != NavigationViewPaneDisplayMode.Left)
            throw new InvalidOperationException("NavigationView must use Left pane.");
        var items = Navigation.MenuItems.OfType<NavigationViewItem>().ToList();
        var expected = new[] { "连接", "通用", "维护与诊断", "安装 Mac 端", "关于" };
        if (items.Count != expected.Length || !items.Select(i => (string)i.Content).SequenceEqual(expected))
            throw new InvalidOperationException($"NavigationView must contain exact 5 tabs: {string.Join(" / ", expected)}.");
        if (!ExtendsContentIntoTitleBar)
            throw new InvalidOperationException("ExtendsContentIntoTitleBar must be true.");
        if (SystemBackdrop is not Microsoft.UI.Xaml.Media.MicaBackdrop)
            throw new InvalidOperationException("MicaBackdrop must be active.");
        if (string.IsNullOrEmpty(_aboutView.VersionLabel))
            throw new InvalidOperationException("AboutView version label missing.");

        int dwmVal = -1;
        int hr = DwmGetWindowAttribute(Hwnd, 20, out dwmVal, sizeof(int));
        int expectedDark = RootGrid.ActualTheme == ElementTheme.Dark ? 1 : 0;
        if (hr != 0 || dwmVal != expectedDark)
            throw new InvalidOperationException($"DWM dark attribute mismatch (hr={hr}, val={dwmVal}, expected={expectedDark}).");

        // Exercise all 5 tabs and theme transitions
        foreach (var t in new[] { "general", "diagnostics", "install", "about", "connect" })
        {
            SelectTab(t);
            await Task.Delay(80);
            if (t == "install" && !_installView.HasReadyDmg)
                throw new InvalidOperationException("InstallMacView did not auto-detect bundled Mac DMG.");
        }

        ApplyTheme("dark");
        if (RootGrid.RequestedTheme != ElementTheme.Dark) throw new InvalidOperationException("Dark theme failed.");
        ApplyTheme("light");
        if (RootGrid.RequestedTheme != ElementTheme.Light) throw new InvalidOperationException("Light theme failed.");
        ApplyTheme("system");

        // Verify rounded DefaultContentDialogStyle is applied on PairingDialog & UninstallDialog
        var dlg = new PairingDialog(_state, "4829") { XamlRoot = RootGrid.XamlRoot };
        if (dlg.Style == null) throw new InvalidOperationException("PairingDialog missing DefaultContentDialogStyle.");
        var uDlg = new UninstallDialog(isInstalledEdition: true) { XamlRoot = RootGrid.XamlRoot };
        if (uDlg.Style == null) throw new InvalidOperationException("UninstallDialog missing DefaultContentDialogStyle.");
        var menu = Services.TrayMenuWindow.BuildMenu("就绪", () => { }, () => { }, () => { }, () => { });
        if (menu.Items.Count < 6) throw new InvalidOperationException("TrayMenuWindow item count mismatch.");

        return true;
    }

    public async Task CapturePreviewScreenshotsAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);
        ApplyPreviewData();
        Activate();
        await Task.Delay(500);

        ApplyTheme("dark");
        foreach (var (tab, file) in new[]
        {
            ("connect",     "win-v11-connect-dark.png"),
            ("general",     "win-v11-general-dark.png"),
            ("diagnostics", "win-v11-maintenance-dark.png"),
            ("install",     "win-v11-install-mac-dark.png"),
            ("about",       "win-v11-about-dark.png")
        })
        {
            SelectTab(tab);
            await Task.Delay(350);
            await CaptureWindowToPngAsync(Path.Combine(outDir, file));
        }

        ApplyTheme("light");
        SelectTab("connect");
        await Task.Delay(350);
        await CaptureWindowToPngAsync(Path.Combine(outDir, "win-v11-connect-light.png"));
    }

    private async Task CaptureWindowToPngAsync(string path)
    {
        nint hwnd = Hwnd;
        if (!GetWindowRect(hwnd, out RECT rc))
            throw new InvalidOperationException("GetWindowRect failed.");
        int w = Math.Max(1, rc.Right - rc.Left);
        int h = Math.Max(1, rc.Bottom - rc.Top);

        byte[] pixels = new byte[w * h * 4];
        nint screenDc = GetDC(0);
        nint memDc = CreateCompatibleDC(screenDc);
        nint hBmp = CreateCompatibleBitmap(screenDc, w, h);
        nint oldObj = SelectObject(memDc, hBmp);
        try
        {
            SetForegroundWindow(hwnd);
            bool ok = PrintWindow(hwnd, memDc, 2); // PW_RENDERFULLCONTENT
            if (!ok)
                BitBlt(memDc, 0, 0, w, h, screenDc, rc.Left, rc.Top, 0x00CC0020);

            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            GetDIBits(memDc, hBmp, 0, (uint)h, pixels, ref bmi, 0);

            // If PrintWindow returned all-black (e.g. DirectComposition), fall back to screen BitBlt
            bool hasContent = false;
            for (int i = 0; i < pixels.Length; i += 256)
                if (pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0) { hasContent = true; break; }
            if (!hasContent)
            {
                BitBlt(memDc, 0, 0, w, h, screenDc, rc.Left, rc.Top, 0x00CC0020);
                GetDIBits(memDc, hBmp, 0, (uint)h, pixels, ref bmi, 0);
            }
        }
        finally
        {
            SelectObject(memDc, oldObj);
            DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }

        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;

        await WritePngAsync(pixels, w, h, path);
    }

    private static async Task WritePngAsync(byte[] bgra, int w, int h, string path)
    {
        using var fs = File.Create(path);
        using var ras = fs.AsRandomAccessStream();
        var enc = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, ras);
        enc.SetPixelData(
            Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,
            (uint)w, (uint)h, 96, 96, bgra);
        await enc.FlushAsync();
    }

    private void OnNavigationChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        _homeView.Visibility = ReferenceEquals(Navigation.SelectedItem, ConnectTab) ? Visibility.Visible : Visibility.Collapsed;
        _generalView.Visibility = ReferenceEquals(Navigation.SelectedItem, GeneralTab) ? Visibility.Visible : Visibility.Collapsed;
        _diagnosticsView.Visibility = ReferenceEquals(Navigation.SelectedItem, DiagnosticsTab) ? Visibility.Visible : Visibility.Collapsed;
        _installView.Visibility = ReferenceEquals(Navigation.SelectedItem, InstallMacTab) ? Visibility.Visible : Visibility.Collapsed;
        _aboutView.Visibility = ReferenceEquals(Navigation.SelectedItem, AboutTab) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTitleBarTheme()
    {
        try
        {
            bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
            int val = dark ? 1 : 0;
            DwmSetWindowAttribute(Hwnd, 20, ref val, sizeof(int));

            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                var bar = AppWindow.TitleBar;
                bar.ButtonBackgroundColor = Colors.Transparent;
                bar.ButtonInactiveBackgroundColor = Colors.Transparent;
                if (dark)
                {
                    bar.ButtonForegroundColor = Colors.White;
                    bar.ButtonInactiveForegroundColor = Color.FromArgb(138, 255, 255, 255);
                    bar.ButtonHoverForegroundColor = Colors.White;
                    bar.ButtonHoverBackgroundColor = Color.FromArgb(21, 255, 255, 255);
                    bar.ButtonPressedForegroundColor = Colors.White;
                    bar.ButtonPressedBackgroundColor = Color.FromArgb(15, 255, 255, 255);
                }
                else
                {
                    bar.ButtonForegroundColor = Color.FromArgb(255, 26, 26, 26);
                    bar.ButtonInactiveForegroundColor = Color.FromArgb(138, 26, 26, 26);
                    bar.ButtonHoverForegroundColor = Colors.Black;
                    bar.ButtonHoverBackgroundColor = Color.FromArgb(21, 0, 0, 0);
                    bar.ButtonPressedForegroundColor = Colors.Black;
                    bar.ButtonPressedBackgroundColor = Color.FromArgb(15, 0, 0, 0);
                }
            }
            UpdateTitleBarInset();
        }
        catch { }
    }

    private void UpdateTitleBarInset()
    {
        try
        {
            double width = 0;
            try { width = AppWindow.TitleBar.RightInset; } catch { }
            if (width <= 0) width = 138;
            TitleBarRightPadding.Width = new GridLength(width);
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("dwmapi.dll", SetLastError = true)] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int val, int size);
    [DllImport("dwmapi.dll", SetLastError = true)] private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out int val, int size);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint newLong);
    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")] private static extern nint CallWindowProc(nint lpPrevWndFunc, nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint hdc, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint dst, int dx, int dy, int w, int h, nint src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint hdc, nint hbmp, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bmi, uint usage);
}
