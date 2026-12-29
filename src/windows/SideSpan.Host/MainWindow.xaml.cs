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
    private readonly InstallMacView _installView;
    private readonly DiagnosticsView _diagnosticsView;
    private readonly Action _onHideToTray;
    private bool _forceClose;

    public MainWindow(HostUiState state, Action onHideToTray, Func<Task> onExitRequested, Func<bool, Task> onUninstallRequested)
    {
        _state = state;
        _onHideToTray = onHideToTray;

        InitializeComponent();

        _homeView = new HomeView(_state);
        _installView = new InstallMacView(_state) { Visibility = Visibility.Collapsed };
        _diagnosticsView = new DiagnosticsView(_state, onExitRequested, onUninstallRequested) { Visibility = Visibility.Collapsed };

        Pages.Children.Add(_homeView);
        Pages.Children.Add(_installView);
        Pages.Children.Add(_diagnosticsView);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        RootGrid.ActualThemeChanged += (_, _) => UpdateTitleBarTheme();
        RootGrid.Loaded += (_, _) => UpdateTitleBarTheme();
        Navigation.SelectedItem = HomeTab;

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
        }
        catch { }
    }

    public void SelectTab(string tag)
    {
        Navigation.SelectedItem = tag switch
        {
            "install" => InstallMacTab,
            "diagnostics" => DiagnosticsTab,
            _ => HomeTab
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
        _homeView.SyncThemeCombo(theme);
        UpdateTitleBarTheme();
    }

    public void ApplyPreviewData()
    {
        _state.ApplyPreviewSnapshot();
        _homeView.LoadFromState();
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
        _forceClose = true;
        Close();
    }

    public async Task<bool> VerifySelfTestAsync()
    {
        await Task.Delay(300);
        if (Navigation.PaneDisplayMode != NavigationViewPaneDisplayMode.Left)
            throw new InvalidOperationException("NavigationView must use Left pane.");
        var items = Navigation.MenuItems.OfType<NavigationViewItem>().ToList();
        if (items.Count != 3 || (string)items[0].Content != "主页" || (string)items[1].Content != "安装 Mac 端" || (string)items[2].Content != "维护与诊断")
            throw new InvalidOperationException("NavigationView must contain 3 expected tabs (主页 / 安装 Mac 端 / 维护与诊断).");
        if (!ExtendsContentIntoTitleBar)
            throw new InvalidOperationException("ExtendsContentIntoTitleBar must be true.");
        if (SystemBackdrop is not Microsoft.UI.Xaml.Media.MicaBackdrop)
            throw new InvalidOperationException("MicaBackdrop must be active.");
        if (string.IsNullOrEmpty(_homeView.AboutVersionLabel))
            throw new InvalidOperationException("HomeView About version label missing.");

        int dwmVal = -1;
        int hr = DwmGetWindowAttribute(Hwnd, 20, out dwmVal, sizeof(int));
        int expectedDark = RootGrid.ActualTheme == ElementTheme.Dark ? 1 : 0;
        if (hr != 0 || dwmVal != expectedDark)
            throw new InvalidOperationException($"DWM dark attribute mismatch (hr={hr}, val={dwmVal}, expected={expectedDark}).");

        // Exercise all 3 tabs and theme transitions
        SelectTab("install");
        await Task.Delay(100);
        if (!_installView.HasReadyDmg)
            throw new InvalidOperationException("InstallMacView did not auto-detect bundled Mac DMG.");
        SelectTab("diagnostics");
        await Task.Delay(100);
        SelectTab("home");
        await Task.Delay(100);

        ApplyTheme("dark");
        if (RootGrid.RequestedTheme != ElementTheme.Dark) throw new InvalidOperationException("Dark theme failed.");
        ApplyTheme("light");
        if (RootGrid.RequestedTheme != ElementTheme.Light) throw new InvalidOperationException("Light theme failed.");
        ApplyTheme("system");

        // Verify rounded DefaultContentDialogStyle is applied on PairingDialog & UninstallDialog
        var dlg = new PairingDialog(_state, "4829") { XamlRoot = RootGrid.XamlRoot };
        if (dlg.Style == null) throw new InvalidOperationException("PairingDialog missing DefaultContentDialogStyle.");
        if (string.IsNullOrEmpty((string)dlg.Title)) throw new InvalidOperationException("PairingDialog missing title.");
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

        // 1. Dark Home (top)
        ApplyTheme("dark");
        SelectTab("home");
        _homeView.ScrollToTop();
        await Task.Delay(400);
        await CaptureWindowToPngAsync(Path.Combine(outDir, "winui-home-dark-top.png"));

        // 2. Dark Home (bottom — Shortcuts + About E946)
        _homeView.ScrollToBottom();
        await Task.Delay(400);
        await CaptureWindowToPngAsync(Path.Combine(outDir, "winui-home-dark-bottom.png"));

        // 3. Light Home (top)
        ApplyTheme("light");
        SelectTab("home");
        _homeView.ScrollToTop();
        await Task.Delay(400);
        await CaptureWindowToPngAsync(Path.Combine(outDir, "winui-home-light.png"));

        // 4. Dark Install Mac (bundled DMG auto-ready)
        ApplyTheme("dark");
        SelectTab("install");
        await Task.Delay(400);
        await CaptureWindowToPngAsync(Path.Combine(outDir, "winui-install-mac-bundled.png"));

        // 5. Dark Maintenance & Diagnostics (with Uninstall card)
        SelectTab("diagnostics");
        await Task.Delay(400);
        await CaptureWindowToPngAsync(Path.Combine(outDir, "winui-maintenance.png"));

        // 6. Dark Home + Rounded Pairing ContentDialog
        SelectTab("home");
        _homeView.ScrollToTop();
        await Task.Delay(300);
        var dlg = new PairingDialog(_state, "4829") { XamlRoot = RootGrid.XamlRoot };
        var showTask = dlg.ShowAsync().AsTask();
        await Task.Delay(500);
        await CaptureWindowToPngAsync(Path.Combine(outDir, "winui-pairing-dialog-rounded.png"));
        dlg.Hide();
        try { await showTask; } catch { }

        // 7. Dark Maintenance + Rounded Uninstall ContentDialog
        SelectTab("diagnostics");
        await Task.Delay(300);
        var uDlg = new UninstallDialog(isInstalledEdition: true) { XamlRoot = RootGrid.XamlRoot };
        var uShowTask = uDlg.ShowAsync().AsTask();
        await Task.Delay(500);
        await CaptureWindowToPngAsync(Path.Combine(outDir, "winui-uninstall-dialog-rounded.png"));
        uDlg.Hide();
        try { await uShowTask; } catch { }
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
        bool showHome = ReferenceEquals(Navigation.SelectedItem, HomeTab);
        bool showInstall = ReferenceEquals(Navigation.SelectedItem, InstallMacTab);
        bool showDiag = ReferenceEquals(Navigation.SelectedItem, DiagnosticsTab);
        _homeView.Visibility = showHome ? Visibility.Visible : Visibility.Collapsed;
        _installView.Visibility = showInstall ? Visibility.Visible : Visibility.Collapsed;
        _diagnosticsView.Visibility = showDiag ? Visibility.Visible : Visibility.Collapsed;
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
