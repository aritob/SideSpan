using System.Net.NetworkInformation;
using Microsoft.UI.Xaml;
using SideSpan.Core.Display;
using SideSpan.Core.Network;
using SideSpan.Core.Orchestration;
using SideSpan.Core.Storage;
using SideSpan.Core.Streaming;
using SideSpan.Host.Services;
using SideSpan.Host.ViewModels;

namespace SideSpan.Host;

public partial class App : Application
{
    private readonly string[] _args;
    private SingleInstanceGuard? _singleInstance;
    private TrayIconController? _tray;
    private TrayMenuWindow? _trayMenu;
    private MainWindow? _mainWindow;
    private HostUiState? _uiState;

    private AppPaths? _paths;
    private DiagnosticLogger? _logger;
    private CredentialStore? _credStore;
    private HostSettingsStore? _settingsStore;
    private DisplayManager? _displayManager;
    private StreamHostController? _streamHost;
    private HeartbeatServer? _heartbeatServer;
    private MdnsAdvertiser? _mdnsAdvertiser;
    private SideSpanHostCoordinator? _coordinator;
    private CancellationTokenSource? _rebindDebounceCts;
    private bool _isIsolated;
    private bool _exiting;
    private int _shutdownRestoreOnce;

    public App(string[] args)
    {
        _args = args;
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        bool selfTest = _args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase));
        bool startMinimized = _args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        string? previewDir = GetArgValue(_args, "--render-preview") ?? GetArgValue(_args, "--preview-capture");
        _isIsolated = selfTest || !string.IsNullOrWhiteSpace(previewDir);

        string mutexName = _isIsolated ? $@"Local\SideSpanHostIso-{Guid.NewGuid():N}" : @"Local\SideSpanHostSingleInstance";
        string eventName = _isIsolated ? $@"Local\SideSpanHostIsoEvt-{Guid.NewGuid():N}" : @"Local\SideSpanHostActivateWindow";
        _singleInstance = new SingleInstanceGuard(mutexName, eventName);
        if (!_singleInstance.IsPrimaryInstance)
        {
            _singleInstance.SignalExistingInstance();
            Environment.Exit(0);
            return;
        }

        string? rootOverride = _isIsolated
            ? Path.Combine(Path.GetTempPath(), $"sidespan-winui-iso-{Guid.NewGuid():N}")
            : null;

        _paths = new AppPaths(rootOverride);
        _paths.EnsureDirectories();
        _logger = new DiagnosticLogger(_paths);
        _credStore = new CredentialStore(_paths);
        _settingsStore = new HostSettingsStore(_paths);
        var settings = _settingsStore.LoadOrCreate();

        _displayManager = new DisplayManager(_paths, _logger);
        var startupHelper = _isIsolated
            ? new StartupRegistryHelper($@"Software\SideSpanIsoTests\{Guid.NewGuid():N}", "SideSpan")
            : new StartupRegistryHelper();

        _uiState = new HostUiState(
            _paths,
            _settingsStore,
            _credStore,
            _logger,
            startupHelper,
            _isIsolated,
            onRestorePrimary: RestorePrimaryAsync,
            onThemeChanged: theme =>
            {
                _mainWindow?.ApplyTheme(theme);
                _trayMenu?.ApplyTheme(theme);
            },
            onEnsurePairingReady: EnsurePairingHostReadyAsync,
            getActiveTargetMonitorPath: () => _coordinator?.ActiveTargetMonitorPath);

        _mainWindow = new MainWindow(
            _uiState,
            onHideToTray: () =>
            {
                _mainWindow?.HideToTray();
                _tray?.ShowHiddenToTrayTipOnce();
            },
            onExitRequested: ExitApplicationAsync,
            onUninstallRequested: UninstallApplicationAsync,
            onSystemEndSession: HandleSystemEndSession);

        if (_isIsolated)
        {
            int code = await RunIsolatedAsync(selfTest, previewDir, rootOverride!);
            Environment.Exit(code);
            return;
        }

        // Native WinUI 3 tray menu owner + Win32 Shell_NotifyIconW
        _trayMenu = new TrayMenuWindow(
            onOpenWindow: () => _mainWindow?.ShowFromTray(),
            onRestorePrimary: () => _ = RestorePrimaryAsync(),
            onOpenInstallMac: () =>
            {
                _mainWindow?.ShowFromTray();
                _mainWindow?.SelectTab("install");
            },
            onExit: () => _ = ExitApplicationAsync());
        _trayMenu.ApplyTheme(settings.Theme?.ToLowerInvariant() ?? "system");

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SideSpan.ico");
        _tray = new TrayIconController(
            iconPath,
            onShowWindow: () => _mainWindow.DispatcherQueue.TryEnqueue(() => _mainWindow?.ShowFromTray()),
            onShowMenu: (x, y) => _mainWindow.DispatcherQueue.TryEnqueue(() =>
                _trayMenu?.ShowAt(x, y, _uiState.CurrentSnapshot().Headline)));

        _singleInstance.StartListening(() => _mainWindow.DispatcherQueue.TryEnqueue(() => _mainWindow?.ShowFromTray()));

        StartLiveHostServices(settings);

        if (!startMinimized)
            _mainWindow.Activate();
        else
            _tray.ShowBalloon("SideSpan", "已在系统托盘就绪，等待 Mac 通过直连网线接入。");
    }

    private void StartLiveHostServices(HostSettings settings)
    {
        try
        {
            var adapter = DirectAdapterSelector.FindDirectAdapter(settings.PreferredAdapterName);
            if (adapter?.IsUp != true) adapter = null;
            _uiState!.RefreshEnvironment();

            var streamSettings = new SunshineHostSettings(
                BasePort: SunshineConfigBuilder.DefaultBasePort,
                AddressFamily: "both",
                HostName: Environment.MachineName);
            _streamHost = new StreamHostController(_paths!, _credStore!, streamSettings, logger: _logger);

            var bindV4 = adapter?.IPv4Address ?? System.Net.IPAddress.Loopback;
            var bindV6 = adapter?.IPv6LinkLocalAddress;
            _heartbeatServer = new HeartbeatServer(bindV4, bindV6, HeartbeatServer.DefaultPort, TimeSpan.FromMilliseconds(4000), _logger);
            _heartbeatServer.Start();

            _mdnsAdvertiser = new MdnsAdvertiser(new MdnsServiceOptions(
                PreferredAdapterName: settings.PreferredAdapterName,
                HostName: Environment.MachineName,
                HostUuid: settings.HostUuid,
                HttpPort: _streamHost.BasePort,
                HttpsPort: _streamHost.HttpsPort,
                HeartbeatPort: HeartbeatServer.DefaultPort), _logger);
            _mdnsAdvertiser.Start();

            _coordinator = new SideSpanHostCoordinator(
                _displayManager!,
                _streamHost,
                _heartbeatServer,
                new CoordinatorOptions(
                    HostUuid: settings.HostUuid,
                    Side: settings.VirtualDisplaySide,
                    ResolveVirtualDisplaySide: () => _settingsStore!.LoadOrCreate().VirtualDisplaySide,
                    Width: 2560,
                    Height: 1600,
                    RefreshHz: 60,
                    CachedVddMonitorPath: settings.CachedVddMonitorPath,
                    CachedVddSunshineOutputName: settings.CachedVddSunshineOutputName,
                    OnVddGuidResolved: (monitorPath, guid) =>
                    {
                        try
                        {
                            _settingsStore!.Update(latest => latest with
                            {
                                CachedVddMonitorPath = monitorPath,
                                CachedVddSunshineOutputName = guid
                            });
                            _logger?.Info("App", $"Cached VDD Sunshine GUID {guid} for {monitorPath}.");
                        }
                        catch (Exception ex)
                        {
                            _logger?.Warn("App", $"Failed to persist cached VDD GUID: {ex.Message}");
                        }
                    }),
                _logger);

            _coordinator.DisplayActivated += () => _mainWindow?.DispatcherQueue.TryEnqueue(() =>
            {
                _uiState!.RefreshDisplaySnapshot();
            });
            _coordinator.StateChanged += (_, args) => _mainWindow?.DispatcherQueue.TryEnqueue(() =>
            {
                _uiState!.ApplyHostState(args.Current, args.Reason, _coordinator?.ActiveMode);
                _tray?.UpdateStatus(_uiState.CurrentSnapshot().Headline);
            });

            _ = _coordinator.StartAsync();

            _uiState.AdapterPreferenceChanged += RefreshAdapter;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAddressChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

            _ = Task.Run(async () =>
            {
                try { await _streamHost.EnsureStartedForPairingAsync(); }
                catch (Exception ex) { _logger?.Warn("App", $"Background pairing pre-warm failed: {ex.Message}"); }
            });
        }
        catch (Exception ex)
        {
            _logger?.Error("App", "Failed to start host services", ex);
            _uiState?.ApplyHostState(HostState.Faulted, ex.Message);
        }
    }

    private async Task EnsurePairingHostReadyAsync()
    {
        if (_coordinator != null) await _coordinator.EnsurePairingHostReadyAsync();
        else if (_streamHost != null) await _streamHost.EnsureStartedForPairingAsync();
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        RefreshAdapter();
    }

    private void RefreshAdapter()
    {
        var next = new CancellationTokenSource();
        var ct = next.Token;
        var oldCts = Interlocked.Exchange(ref _rebindDebounceCts, next);
        oldCts?.Cancel();
        oldCts?.Dispose();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, ct);
                if (ct.IsCancellationRequested || _heartbeatServer == null || _settingsStore == null) return;
                var settings = _settingsStore.LoadOrCreate();
                var adapter = DirectAdapterSelector.FindDirectAdapter(settings.PreferredAdapterName);
                if (adapter?.IsUp != true) adapter = null;
                _mdnsAdvertiser?.ReconfigureAdapter(settings.PreferredAdapterName);
                try
                {
                    await _heartbeatServer.RebindAsync(adapter?.IPv4Address ?? System.Net.IPAddress.Loopback, adapter?.IPv6LinkLocalAddress, ct);
                }
                finally
                {
                    if (!ct.IsCancellationRequested)
                        _mainWindow?.DispatcherQueue.TryEnqueue(() => _uiState?.RefreshEnvironment());
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger?.Warn("App", $"Heartbeat hot-rebind failed: {ex.Message}"); }
        }, ct);
    }

    private async Task<DisplayRestoreResult> RestorePrimaryAsync()
    {
        if (_coordinator != null)
            return await _coordinator.RestorePrimaryAsync();
        if (!_isIsolated && _displayManager != null)
        {
            try
            {
                var stale = _displayManager.RecoverStaleMarkerIfAny();
                if (stale != null) return stale.ToRestoreResult();
                var record = _displayManager.TryReadRecoveryMarker();
                if (record.State != MarkerState.Missing)
                    return new(DisplayRestoreStatus.Failed, record.Message, 0, false);
                return _displayManager.TryDeactivateOrphanVirtualDisplay(knownSideSpanMonitorPath: _settingsStore?.LoadOrCreate().CachedVddMonitorPath, rescueWindows: true);
            }
            catch { return new(DisplayRestoreStatus.Failed, "显示恢复失败，请检查记录或导出诊断。", 0, false); }
        }
        return new DisplayRestoreResult(DisplayRestoreStatus.NothingToRestore, "当前未检测到启用中的虚拟副屏，无需恢复。", 0, false);
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        HandleSystemEndSession();
    }

    private void HandleSystemEndSession()
    {
        if (Interlocked.Exchange(ref _shutdownRestoreOnce, 1) != 0)
            return;
        try
        {
            _logger?.Info("App", "System end-session / process exit hook triggered; running bounded synchronous restore.");
            _coordinator?.EmergencyShutdownRestore(TimeSpan.FromMilliseconds(2500));
            _streamHost?.Dispose();
            _streamHost = null;
        }
        catch (Exception ex)
        {
            _logger?.Warn("App", $"System end-session restore warning: {ex.Message}");
        }
    }

    private async Task UninstallApplicationAsync(bool removeDataDir)
    {
        if (_exiting) return;
        string? uninstaller = AppLayout.UninstallerExePath;
        if (uninstaller != null)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uninstaller)
                {
                    UseShellExecute = true,
                    WorkingDirectory = AppLayout.AppRoot
                });
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                _logger?.Warn("App", ex.Message);
                if (_mainWindow?.Content is Microsoft.UI.Xaml.FrameworkElement root)
                    await new Microsoft.UI.Xaml.Controls.ContentDialog
                    {
                        XamlRoot = root.XamlRoot, Title = "未启动卸载程序",
                        Content = "卸载已取消或无法启动，SideSpan 将继续运行。", CloseButtonText = "确定"
                    }.ShowAsync();
            }
            return;
        }
        _exiting = true;
        try
        {
            await ShutdownServicesAsync();
            try
            {
                new StartupRegistryHelper().SetEnabled(false, AppLayout.LauncherExePath, "--minimized");
            }
            catch { }

            {
                ShortcutHelper.RemoveAllShortcuts();
                if (removeDataDir && _paths != null && Directory.Exists(_paths.RootDirectory))
                {
                    try { Directory.Delete(_paths.RootDirectory, recursive: true); } catch { }
                }
            }
        }
        finally
        {
            _mainWindow?.ForceClose();
            Environment.Exit(0);
        }
    }

    private async Task ShutdownServicesAsync()
    {
        if (_uiState != null) _uiState.AdapterPreferenceChanged -= RefreshAdapter;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAddressChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        _rebindDebounceCts?.Cancel();
        _rebindDebounceCts?.Dispose();
        if (_coordinator != null)
        {
            await _coordinator.StopAsync();
            _coordinator.Dispose();
            _coordinator = null;
        }
        if (_mdnsAdvertiser != null)
        {
            await _mdnsAdvertiser.StopAsync();
            _mdnsAdvertiser.Dispose();
            _mdnsAdvertiser = null;
        }
        if (_heartbeatServer != null)
        {
            await _heartbeatServer.StopAsync();
            _heartbeatServer.Dispose();
            _heartbeatServer = null;
        }
        _streamHost?.Dispose();
        _streamHost = null;
        _tray?.Dispose();
        _tray = null;
        _trayMenu?.Close();
        _trayMenu = null;
        _logger?.Dispose();
        _singleInstance?.Dispose();
    }

    private async Task ExitApplicationAsync()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            await ShutdownServicesAsync();
            _mainWindow?.ForceClose();
        }
        finally
        {
            Environment.Exit(0);
        }
    }

    private async Task<int> RunIsolatedAsync(bool selfTest, string? previewDir, string tempRoot)
    {
        try
        {
            _mainWindow!.Activate();
            if (!string.IsNullOrWhiteSpace(previewDir))
                await _mainWindow.CapturePreviewScreenshotsAsync(previewDir);

            if (selfTest)
            {
                _mainWindow.ApplyPreviewData();
                await _mainWindow.VerifySelfTestAsync();
                Console.WriteLine($"PASS: WinUI 3 SideSpan.Host {_uiState!.AppVersionText} self-test OK (Mica, DWM titlebar, 5 tabs, themes, UpdateChecker, rounded dialogs, TrayMenu).");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL: {ex}");
            return 1;
        }
        finally
        {
            _mainWindow?.ForceClose();
            _logger?.Dispose();
            _singleInstance?.Dispose();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static string? GetArgValue(string[] args, string key)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(key, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }
}
