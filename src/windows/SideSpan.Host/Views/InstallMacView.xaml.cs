using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SideSpan.Core.Install;
using SideSpan.Core.Network;
using SideSpan.Host.Services;
using SideSpan.Host.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace SideSpan.Host.Views;

public sealed partial class InstallMacView : UserControl
{
    private readonly HostUiState _state;
    private readonly DmgHttpServer _httpServer;
    private CancellationTokenSource? _httpCts;
    private CancellationTokenSource? _sshCts;
    private string? _bundledDmgPath;
    private string? _selectedDmgPath;
    private string? _selectedSha256;
    private bool _usingCustomDmg;
    private nint _ownerHwnd;

    public InstallMacView(HostUiState state)
    {
        _state = state;
        _httpServer = new DmgHttpServer(_state.Logger);
        InitializeComponent();
        Loaded += (_, _) => { _state.AddressesChanged += RefreshAddress; RefreshAddress(); };
        Unloaded += (_, _) => _state.AddressesChanged -= RefreshAddress;
        LoadInitialDmg();
    }

    public bool HasReadyDmg => !string.IsNullOrWhiteSpace(_selectedDmgPath) && File.Exists(_selectedDmgPath);

    public void SetOwnerWindowHandle(nint hwnd) => _ownerHwnd = hwnd;

    public void ApplyPreviewData()
    {
        string? realBundled = AppLayout.FindBundledMacDmgPath();
        if (realBundled != null)
        {
            _bundledDmgPath = realBundled;
            UseDmg(realBundled, isCustom: false);
        }
        else
        {
            DmgMetaText.Text = "已内置 Mac 安装包：SideSpan-1.1.0-x86_64.dmg（3.09 MB · SHA-256 已校验）";
            ResetBundledBtn.Visibility = Visibility.Collapsed;
        }
        ShareUrlText.Text = "http://192.168.88.1:8765/";
        HttpStatusText.Text = "状态：已就绪，点击「开启直连下载」即可通过网线发送给 Mac（完成后自动关闭）";
        SshStatusText.Text = "已校验 known_hosts，自动复用内置 DMG";
        AdvancedSshExpander.IsExpanded = false;
    }

    private void LoadInitialDmg()
    {
        _bundledDmgPath = AppLayout.FindBundledMacDmgPath();
        if (_bundledDmgPath != null)
        {
            UseDmg(_bundledDmgPath, isCustom: false);
            return;
        }

        if (!_state.IsIsolated)
        {
            var settings = _state.SettingsStore.LoadOrCreate();
            if (!string.IsNullOrWhiteSpace(settings.LastMacDmgPath) && File.Exists(settings.LastMacDmgPath))
            {
                UseDmg(settings.LastMacDmgPath, isCustom: true);
                return;
            }
        }

        _selectedDmgPath = null;
        _selectedSha256 = null;
        DmgMetaText.Text = "未检测到内置 Mac 安装包，请点击右侧「更换其他 DMG…」手动选择。";
        ResetBundledBtn.Visibility = Visibility.Collapsed;
    }

    private string? _address;
    private string ScopeHint => _address?.Contains(':') == true
        ? " 纯 IPv6 直连模式，请在 Mac Safari 打开上方 .local 地址。如使用裸 IPv6，请将作用域替换为 Mac 有线网口名（如 %en7）。" : "";

    private void RefreshAddress()
    {
        var address = _state.DirectIPv4 ?? _state.DirectIPv6LinkLocal;
        if (_address != address) _httpCts?.Cancel();
        _address = address;
        ShareUrlText.Text = address == null ? "暂无可用的有线地址" :
            $"http://{(address.Contains(':') ? _state.DirectMdnsHostName : address)}:8765/";
    }

    private void UseDmg(string path, bool isCustom)
    {
        _selectedDmgPath = path;
        _usingCustomDmg = isCustom;
        ResetBundledBtn.Visibility = (isCustom && _bundledDmgPath != null && File.Exists(_bundledDmgPath))
            ? Visibility.Visible
            : Visibility.Collapsed;
        _selectedSha256 = null;
        _ = UpdateMeta(path, isCustom);
    }

    private async Task UpdateMeta(string path, bool isCustom)
    {
        try
        {
            var fi = new FileInfo(path);
            var hash = await DmgHttpServer.ComputeSha256Async(path, CancellationToken.None);
            if (path != _selectedDmgPath) return;
            _selectedSha256 = hash;
            string name = Path.GetFileName(path);
            string prefix = isCustom ? "自定义安装包" : "已内置 Mac 安装包";
            DmgMetaText.Text = $"{prefix}：{name}（{fi.Length / 1048576.0:F2} MB · SHA-256：{_selectedSha256[..16]}…{_selectedSha256[^6..]}）";
        }
        catch (Exception ex)
        {
            _selectedSha256 = null;
            DmgMetaText.Text = $"读取 DMG 失败：{ex.Message}";
        }
    }

    private void OnResetBundledClick(object sender, RoutedEventArgs e)
    {
        if (_bundledDmgPath != null && File.Exists(_bundledDmgPath))
            UseDmg(_bundledDmgPath, isCustom: false);
    }

    private async void OnBrowseDmgClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            if (_ownerHwnd != 0)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, _ownerHwnd);
            picker.FileTypeFilter.Add(".dmg");
            var file = await picker.PickSingleFileAsync();
            if (file != null)
            {
                bool isCustom = _bundledDmgPath == null || !string.Equals(Path.GetFullPath(file.Path), Path.GetFullPath(_bundledDmgPath), StringComparison.OrdinalIgnoreCase);
                UseDmg(file.Path, isCustom);
                if (!_state.IsIsolated && isCustom)
                {
                    _state.SettingsStore.Update(latest => latest with { LastMacDmgPath = file.Path });
                }
            }
        }
        catch (Exception ex)
        {
            HttpStatusText.Text = $"状态：选择文件失败（{ex.Message}）。";
        }
    }

    private void OnCopyUrlClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(ShareUrlText.Text);
            Clipboard.SetContent(pkg);
            HttpStatusText.Text = $"状态：已复制地址 {ShareUrlText.Text}";
        }
        catch (Exception ex)
        {
            HttpStatusText.Text = $"状态：复制失败（{ex.Message}）。";
        }
    }

    private async void OnToggleHttpClick(object sender, RoutedEventArgs e)
    {
        if (_httpCts != null)
        {
            await _httpCts.CancelAsync();
            return;
        }
        if (string.IsNullOrWhiteSpace(_selectedDmgPath) || !File.Exists(_selectedDmgPath))
        {
            HttpStatusText.Text = "状态：未找到可用 DMG，请点击「更换其他 DMG…」选择安装包。";
            return;
        }

        RefreshAddress();
        if (_address == null) { HttpStatusText.Text = "请先连接有线网卡。"; return; }
        _httpCts = new CancellationTokenSource();
        ToggleHttpBtn.Content = "停止下载服务";
        HttpStatusText.Text = "状态：正在直连网口启动只读 HTTP 服务…";

        try
        {
            bool completed = await _httpServer.RunAsync(
                new DmgHttpServerOptions(_selectedDmgPath, _address, 8765, TimeSpan.FromMinutes(5), AutoExitAfterComplete: true, IPv4Mask: _state.IPv4Mask, DisplayHostName: _state.DirectMdnsHostName),
                onListening: (_, url) => DispatcherQueue.TryEnqueue(() =>
                {
                    ShareUrlText.Text = url;
                    HttpStatusText.Text = "状态：服务已就绪，请在 Mac Safari 打开上方地址下载（下载完成自动关闭）。" + ScopeHint;
                }),
                ct: _httpCts.Token);

            HttpStatusText.Text = completed
                ? "状态：下载完成，临时 HTTP 服务已自动关闭。"
                : "状态：服务已关闭（超时）。";
        }
        catch (OperationCanceledException)
        {
            HttpStatusText.Text = "状态：已手动停止下载服务。";
        }
        catch (Exception ex)
        {
            _state.Logger.Error("InstallMac", "HTTP DMG server error", ex);
            HttpStatusText.Text = $"状态：启动失败（{ex.Message}）。";
        }
        finally
        {
            _httpCts?.Dispose();
            _httpCts = null;
            ToggleHttpBtn.Content = "开启直连下载";
        }
    }

    private async void OnSshInstallClick(object sender, RoutedEventArgs e)
    {
        if (_state.IsIsolated)
        {
            SshStatusText.Text = "隔离预览模式：不执行 SSH 安装。";
            return;
        }
        if (string.IsNullOrWhiteSpace(_selectedDmgPath) || !File.Exists(_selectedDmgPath))
        {
            SshStatusText.Text = "未找到可用的 DMG 文件。";
            return;
        }
        if (string.IsNullOrWhiteSpace(_selectedSha256)) await UpdateMeta(_selectedDmgPath, _usingCustomDmg);
        if (string.IsNullOrWhiteSpace(_selectedSha256)) return;

        _sshCts = new CancellationTokenSource();
        var token = _sshCts.Token;
        SshInstallBtn.IsEnabled = false;
        SshStatusText.Text = "正在校验指纹并推送安装到 ~/Applications…";
        try
        {
            var installer = new MacSshInstaller(_state.Logger);
            string host = SshHostBox.Text.Trim();
            string? fp = string.IsNullOrWhiteSpace(SshFpBox.Text) ? null : SshFpBox.Text.Trim();
            var res = await Task.Run(() => installer.Install(new MacSshInstallOptions(
                Host: host, DmgPath: _selectedDmgPath, ExpectedSha256: _selectedSha256!, ExpectedFingerprint: fp,
                TargetDir: "~/Applications", AppName: "SideSpan.app", CancellationToken: token)));
            SshStatusText.Text = res.Success
                ? $"安装成功（耗时 {res.TotalMs} ms，指纹 {res.VerifiedFingerprint}）。"
                : $"已中止/回滚（exit={res.ExitCode}）：{res.Message}";
        }
        catch (Exception ex)
        {
            SshStatusText.Text = $"安装失败：{ex.Message}";
        }
        finally
        {
            _sshCts?.Dispose();
            _sshCts = null;
            SshInstallBtn.IsEnabled = true;
        }
    }

    public void StopServerIfRunning()
    {
        _sshCts?.Cancel();
        try { _httpCts?.Cancel(); } catch { }
    }
}
