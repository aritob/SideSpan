using System.Net.NetworkInformation;
using SideSpan.Core.Display;
using SideSpan.Core.Network;
using SideSpan.Core.Orchestration;
using SideSpan.Core.Storage;
using SideSpan.Core.Streaming;
using SideSpan.Core.Update;

namespace SideSpan.Host.ViewModels;

public sealed record HostStatusSnapshot(
    HostState State,
    string Headline,
    string ModeTag,
    string Subtitle,
    string EngineHeadline,
    string EngineTag,
    string EngineSubtitle,
    string EnvironmentDetails,
    string? DirectIPv4,
    bool IsHealthy,
    bool IsWarning);

/// <summary>
/// Framework-agnostic host controller state model consumed by WinUI 3 views.
/// Zero WPF/WinForms dependencies.
/// </summary>
public sealed class HostUiState
{
    private readonly AppPaths _paths;
    private readonly HostSettingsStore _settingsStore;
    private readonly CredentialStore _credStore;
    private readonly DiagnosticLogger _logger;
    private readonly StartupRegistryHelper _startupHelper;
    private readonly bool _isIsolated;
    private readonly Func<Task<DisplayRestoreResult>> _onRestorePrimary;
    private readonly Func<Task> _onEnsurePairingReady;
    private readonly Action<string> _onThemeChanged;

    private HostSettings _settings;
    private HostState _state = HostState.WaitingForMac;
    private string _stateReason = "waiting";
    private string? _directIPv4;
    private string _adapterName = "以太网";
    private bool _adapterUp = true;
    private string _adapterIPv6 = "fe80::";
    private string _vddFriendly = "VDD by MTT";
    private bool _vddDetected;
    private bool _vddActive;
    private bool _targetUnavailable;
    private readonly Func<string?>? _getActiveTargetMonitorPath;
    private string _activeModeTag = "2560×1600 @ 60Hz";
    private string _sunshineEncoder = "auto";

    public HostUiState(
        AppPaths paths,
        HostSettingsStore settingsStore,
        CredentialStore credStore,
        DiagnosticLogger logger,
        StartupRegistryHelper startupHelper,
        bool isIsolated,
        Func<Task<DisplayRestoreResult>> onRestorePrimary,
        Action<string> onThemeChanged,
        Func<Task>? onEnsurePairingReady = null,
        Func<string?>? getActiveTargetMonitorPath = null)
    {
        _getActiveTargetMonitorPath = getActiveTargetMonitorPath;
        _paths = paths;
        _settingsStore = settingsStore;
        _credStore = credStore;
        _logger = logger;
        _startupHelper = startupHelper;
        _isIsolated = isIsolated;
        _onRestorePrimary = onRestorePrimary;
        _onThemeChanged = onThemeChanged;
        _onEnsurePairingReady = onEnsurePairingReady ?? (() => Task.CompletedTask);
        _settings = _settingsStore.LoadOrCreate();
        if (!_isIsolated) _settings = _settings with { AutoStartEnabled = _startupHelper.IsEnabled() };
    }

    public AppPaths Paths => _paths;
    public HostSettingsStore SettingsStore => _settingsStore;
    public DiagnosticLogger Logger => _logger;
    public bool IsIsolated => _isIsolated;
    public string AppVersionText => $"v{typeof(HostUiState).Assembly.GetName().Version?.ToString(3) ?? "1.1.0"}";
    public string DirectMdnsHostName => MdnsAdvertiser.HostLabel(Environment.MachineName) + ".local";
    public string? DirectIPv4 => _directIPv4;
    public string? DirectIPv6LinkLocal { get; private set; }
    public System.Net.IPAddress? IPv4Mask { get; private set; }
    public event Action? AdapterPreferenceChanged;
    public event Action? AddressesChanged;
    public string LastPairedDeviceName => string.IsNullOrWhiteSpace(_settings.LastPairedDeviceName) ? "MacBook" : _settings.LastPairedDeviceName;
    public bool AutoStartEnabled => _settings.AutoStartEnabled;
    public string VirtualDisplaySide => string.Equals(_settings.VirtualDisplaySide, "left", StringComparison.OrdinalIgnoreCase) ? "left" : "right";
    public string? PreferredAdapterName => _settings.PreferredAdapterName;

    public string ThemePreference => _settings.Theme?.ToLowerInvariant() switch
    {
        "light" => "light",
        "dark" => "dark",
        _ => "system"
    };

    public event Action<HostStatusSnapshot>? SnapshotChanged;

    public IReadOnlyList<string> GetAdapterOptions()
    {
        var list = new List<string> { "自动检测直连有线网卡" };
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(DirectAdapterSelector.IsEligibleWiredAdapter))
        {
            if (!list.Contains(nic.Name))
                list.Add(nic.Name);
        }
        if (!string.IsNullOrWhiteSpace(_settings.PreferredAdapterName) && !list.Contains(_settings.PreferredAdapterName))
            list.Add(_settings.PreferredAdapterName);
        return list;
    }

    public string SelectedAdapterDisplay => string.IsNullOrWhiteSpace(_settings.PreferredAdapterName)
        ? "自动检测直连有线网卡"
        : _settings.PreferredAdapterName!;

    public void SetPreferredAdapter(string displayChoice)
    {
        string? pref = displayChoice == "自动检测直连有线网卡" ? null : displayChoice;
        if (_settings.PreferredAdapterName == pref) return;
        _settings = _settingsStore.Update(current => current with { PreferredAdapterName = pref });
        AdapterPreferenceChanged?.Invoke();
        RefreshEnvironment();
    }

    public void SetVirtualDisplaySide(string side)
    {
        string normalized = string.Equals(side, "left", StringComparison.OrdinalIgnoreCase) ? "left" : "right";
        if (_settings.VirtualDisplaySide == normalized) return;
        _settings = _settingsStore.Update(current => current with { VirtualDisplaySide = normalized });
    }

    public (bool Ok, string Message) SetAutoStart(bool enabled)
    {
        string exePath = Services.AppLayout.LauncherExePath;
        try
        {
            if (!_isIsolated)
                _startupHelper.SetEnabled(enabled, exePath, "--minimized");
            _settings = _settingsStore.Update(current => current with { AutoStartEnabled = enabled });
            return (true, enabled ? "已开启开机自启动（登录后静默驻留托盘）。" : "已关闭开机自启动。");
        }
        catch (Exception ex)
        {
            _logger.Error("Settings", "Failed to toggle startup registry key", ex);
            return (false, $"开机自启动设置失败：{ex.Message}");
        }
    }

    public void SetTheme(string theme)
    {
        string normalized = theme is "light" or "dark" ? theme : "system";
        _settings = _settingsStore.Update(current => current with { Theme = normalized });
        _onThemeChanged(normalized);
    }

    private void RefreshDisplay()
    {
        try
        {
            var all = DisplayTopology.Enumerate(activeOnly: false);
            string? target = _getActiveTargetMonitorPath?.Invoke();
            var vdd = DisplayManager.SelectDisplayForUi(all, target, _settingsStore.LoadOrCreate().CachedVddMonitorPath,
                DisplayManager.BuildMatcher(null, null));
            _targetUnavailable = !string.IsNullOrWhiteSpace(target) && vdd == null;
            _vddDetected = vdd != null;
            _vddActive = vdd?.IsActive ?? false;
            _vddFriendly = _targetUnavailable ? "目标屏已断开" : vdd?.FriendlyName ?? "Virtual Display Driver (MttVDD)";
            if (vdd != null && vdd.IsActive && vdd.Width > 0 && vdd.Height > 0)
                _activeModeTag = $"{vdd.Width}×{vdd.Height} @ {Math.Round(vdd.RefreshHz):0}Hz";
            else
                _activeModeTag = _targetUnavailable ? "不可用" : "2560×1600 @ 60Hz";
        }
        catch (Exception ex) { _logger.Warn("UI", ex.Message); }
    }

    public void RefreshDisplaySnapshot()
    {
        RefreshDisplay();
        RaiseSnapshot();
    }

    public void ApplyHostState(HostState state, string reason, string? mode = null)
    {
        _state = state;
        if (state is HostState.Streaming or HostState.WaitingForMac)
            _activeModeTag = mode ?? "2560×1600 @ 60Hz";
        _stateReason = reason;
        RefreshDisplay();
        RaiseSnapshot();
    }

    public void ApplyPreviewSnapshot()
    {
        _state = HostState.Streaming;
        _stateReason = "preview";
        _directIPv4 = DirectIPv6LinkLocal = null;
        IPv4Mask = null;
        _adapterName = "以太网";
        _adapterUp = true;
        _adapterIPv6 = "fe80::93da:d860:8c52:19ba%21";
        _vddDetected = true;
        _vddActive = true;
        _vddFriendly = "VDD by MTT";
        _activeModeTag = "2560×1600 @ 60Hz";
        _sunshineEncoder = "nvenc";
        RaiseSnapshot();
    }

    public void RefreshEnvironment()
    {
        if (!_isIsolated) _settings = _settings with { AutoStartEnabled = _startupHelper.IsEnabled() };
        if (_isIsolated)
        {
            RaiseSnapshot();
            return;
        }
        try
        {
            _directIPv4 = DirectIPv6LinkLocal = null;
            IPv4Mask = null;
            var adapter = DirectAdapterSelector.FindDirectAdapter(_settings.PreferredAdapterName);
            if (adapter is { IsUp: true })
            {
                _adapterName = adapter.Name;
                _adapterUp = adapter.IsUp;
                _directIPv4 = adapter.IPv4Address?.ToString();
                DirectIPv6LinkLocal = adapter.IPv6LinkLocalAddress?.ToString();
                IPv4Mask = adapter.IPv4Mask;
                _adapterIPv6 = adapter.IPv6LinkLocalAddress?.ToString() ?? "未获取";
            }
            else
            {
                _adapterName = "未检测到有线网口";
                _adapterUp = false;
                _adapterIPv6 = "无";
            }

            RefreshDisplay();
        }
        catch (Exception ex)
        {
            _logger.Warn("UI", $"Environment refresh warning: {ex.Message}");
        }
        RaiseSnapshot();
        AddressesChanged?.Invoke();
    }

    public HostStatusSnapshot CurrentSnapshot()
    {
        (string head, string modeTag, string sub, bool healthy, bool warn) = _state switch
        {
            HostState.Streaming => ("运行中", _activeModeTag, $"{_adapterName}已连接 · 扩展模式", true, false),
            HostState.ActivatingDisplay => ("正在准备副屏", "", "正在唤醒虚拟屏并绑定串流实例", false, true),
            HostState.Recovering => ("正在恢复主屏", "", "正在停止串流并拉回离屏窗口", false, true),
            HostState.Faulted when _stateReason == "target_review_required" =>
                ("无法确认活动显示路径", "", "已保留现有布局，请点击「恢复主屏」复查。", false, true),
            HostState.Faulted when _stateReason == "snapshot_save_failed" =>
                ("显示快照保存失败", "", "显示布局未改动。请点击「恢复主屏」重试。", false, true),
            HostState.Faulted when _stateReason == "marker_damaged" =>
                ("记录损坏", "", new MarkerRead(MarkerState.Damaged).Message, false, true),
            HostState.Faulted when _stateReason == "marker_unreadable" =>
                ("暂时无法读取", "", new MarkerRead(MarkerState.Unreadable).Message, false, true),
            HostState.Faulted when _stateReason == "stale_recovery_failed" =>
                ("异常需处理", "", "显示恢复未完成，请先点击「恢复主屏」重试后再连接", false, true),
            HostState.Faulted => ("异常需处理", "", "请点击「恢复主屏」或前往维护与诊断导出日志", false, true),
            HostState.WaitingForMac => ("等待 Mac 连接", "", $"{_adapterName}{(_adapterUp ? "已连接" : "未插线")} · 自动发现就绪", true, false),
            _ => ("服务待机", "", "等待启动", false, false)
        };

        string engHead = _targetUnavailable ? "目标屏不可用" : _vddDetected ? (_vddActive ? "就绪（运行中）" : "就绪（待机）") : "未检测到 VDD";
        string engTag = _targetUnavailable ? "已断开" : _vddDetected ? $"VDD {_activeModeTag}" : "需要安装 MttVDD";
        string engSub = $"{_vddFriendly} · 端口 48989 · 隔离运行（{_sunshineEncoder}）";

        string details = string.Join(Environment.NewLine, [
            $"SideSpan Windows {AppVersionText}",
            $"网卡：{_adapterName}（{(_adapterUp ? "已连接" : "未插线")}）",
            $"IPv4：{_directIPv4}",
            $"IPv6 Link-Local：{_adapterIPv6}",
            $"mDNS 广播：_sidespan._udp.local.",
            $"虚拟屏：{_vddFriendly}（{(_vddDetected ? (_vddActive ? "已启用" : "待机") : "未检测到")}，{_activeModeTag}）",
            $"私有串流端口：HTTP 48989 / WebUI 48990 / 心跳 UDP 48995",
            $"状态机：{_state} ({_stateReason})"
        ]);

        return new HostStatusSnapshot(_state, head, modeTag, sub, engHead, engTag, engSub, details, _directIPv4, healthy, warn);
    }

    public async Task<DisplayRestoreResult> RestorePrimaryAsync()
    {
        try
        {
            var res = await _onRestorePrimary();
            RefreshEnvironment();
            return res;
        }
        catch (Exception ex)
        {
            _logger.Error("UI", "Manual restore failed", ex);
            return new DisplayRestoreResult(DisplayRestoreStatus.Failed, $"恢复主屏失败：{ex.Message}", 0, false);
        }
    }

    public async Task<(bool Ok, string Message)> SubmitPairingPinAsync(string pin, string deviceName)
    {
        string cleanPin = pin.Trim();
        if (cleanPin.Length != 4 || !cleanPin.All(char.IsDigit))
            return (false, "请输入 4 位数字配对码（PIN）。");

        if (_isIsolated)
            return (true, $"隔离测试模式：已校验 4 位配对码（设备：{deviceName}）。");

        try
        {
            await _onEnsurePairingReady();
            var creds = _credStore.TryLoad();
            if (creds == null)
                return (false, "私有串流实例初始化失败，请查看脱敏日志。");

            int webUiPort = SunshineConfigBuilder.GetWebUiPort(SunshineConfigBuilder.DefaultBasePort);
            using var api = new SunshineApiClient(webUiPort, useHttps: true, _logger);
            string name = string.IsNullOrWhiteSpace(deviceName) ? "MacBook" : deviceName.Trim();
            var res = await api.SubmitPinAsync(creds, cleanPin, name);
            if (res.Success)
            {
                _settings = _settingsStore.Update(current => current with { LastPairedDeviceName = name });
                return (true, $"已成功配对设备「{name}」，后续连接免输 PIN。");
            }

            string hint = res.ErrorKind switch
            {
                SunshineApiErrorKind.Conflict => "已有配对请求正在处理，请等待几秒后重试（409）。",
                SunshineApiErrorKind.Unauthorized => "管理凭据校验失败（401），请重启 SideSpan 重试。",
                SunshineApiErrorKind.BadRequest => "配对码无效或已过期（400），请在 Mac 端重新发起配对。",
                _ => $"配对失败：{res.Message}"
            };
            return (false, hint);
        }
        catch (Exception ex)
        {
            return (false, $"配对异常：{ex.Message}");
        }
    }

    public Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
        => UpdateChecker.CheckLatestAsync(AppVersionText, ct: ct);

    public (bool Ok, string Message) ExportRedactedLogs(string targetFilePath)
    {
        try
        {
            _logger.ExportRedactedToFile(targetFilePath);
            return (true, $"已导出脱敏诊断日志：{Path.GetFileName(targetFilePath)}");
        }
        catch (Exception ex)
        {
            return (false, $"导出日志失败：{ex.Message}");
        }
    }

    private void RaiseSnapshot() => SnapshotChanged?.Invoke(CurrentSnapshot());
}
