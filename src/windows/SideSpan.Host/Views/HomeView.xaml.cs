using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SideSpan.Host.Services;
using SideSpan.Host.ViewModels;

namespace SideSpan.Host.Views;

public sealed partial class HomeView : UserControl
{
    private readonly HostUiState _state;
    private bool _loading;

    public HomeView(HostUiState state)
    {
        _state = state;
        InitializeComponent();
        AboutVersionText.Text = _state.AppVersionText;
        LoadFromState();
        _state.SnapshotChanged += snap => DispatcherQueue.TryEnqueue(() => ApplySnapshot(snap));
    }

    public string AboutVersionLabel => AboutVersionText.Text;

    public void ScrollToTop() => PageScroll.ChangeView(null, 0, null, disableAnimation: true);

    public void ScrollToBottom()
    {
        PageScroll.UpdateLayout();
        PageScroll.ChangeView(null, PageScroll.ScrollableHeight, null, disableAnimation: true);
    }

    public void LoadFromState()
    {
        _loading = true;
        try
        {
            SideCombo.SelectedIndex = _state.VirtualDisplaySide == "left" ? 1 : 0;
            AutoStartToggle.IsOn = _state.AutoStartEnabled;
            ThemeCombo.SelectedIndex = _state.ThemePreference switch
            {
                "light" => 1,
                "dark" => 2,
                _ => 0
            };
            PopulateAdapters();
            ApplySnapshot(_state.CurrentSnapshot());
        }
        finally
        {
            _loading = false;
        }
    }

    public void SyncThemeCombo(string theme)
    {
        _loading = true;
        try
        {
            ThemeCombo.SelectedIndex = theme switch
            {
                "light" => 1,
                "dark" => 2,
                _ => 0
            };
        }
        finally { _loading = false; }
    }

    private void PopulateAdapters()
    {
        AdapterCombo.Items.Clear();
        var options = _state.GetAdapterOptions();
        foreach (var opt in options) AdapterCombo.Items.Add(opt);
        int idx = -1;
        for (int i = 0; i < options.Count; i++)
            if (options[i] == _state.SelectedAdapterDisplay) { idx = i; break; }
        AdapterCombo.SelectedIndex = idx >= 0 ? idx : 0;
    }

    public void ApplySnapshot(HostStatusSnapshot snap)
    {
        StatusHeadlineText.Text = snap.Headline;
        StatusSubtitleText.Text = snap.Subtitle;
        AdapterDetailText.Text = snap.AdapterSummary;
        VddStatusText.Text = snap.VddSummary;
        SunshineStatusText.Text = snap.SunshineSummary;

        HealthyIcon.Visibility = snap.IsHealthy ? Visibility.Visible : Visibility.Collapsed;
        WarnIcon.Visibility = snap.IsWarning ? Visibility.Visible : Visibility.Collapsed;
        IdleIcon.Visibility = (!snap.IsHealthy && !snap.IsWarning) ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowFeedback(string message, InfoBarSeverity severity)
    {
        FeedbackBar.Message = message;
        FeedbackBar.Severity = severity;
        FeedbackBar.Visibility = Visibility.Visible;
        FeedbackBar.IsOpen = true;
    }

    private async void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        RestoreButton.IsEnabled = false;
        try
        {
            var (ok, msg) = await _state.RestorePrimaryAsync();
            ShowFeedback(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        }
        finally { RestoreButton.IsEnabled = true; }
    }

    private async void OnPairClick(object sender, RoutedEventArgs e)
    {
        var dialog = new PairingDialog(_state) { XamlRoot = XamlRoot };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
            ShowFeedback("配对操作已成功完成，后续连接免输 PIN。", InfoBarSeverity.Success);
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        _state.RefreshEnvironment();
        ShowFeedback("已刷新直连网卡与虚拟屏状态。", InfoBarSeverity.Informational);
    }

    private void OnRefreshAdaptersClick(object sender, RoutedEventArgs e)
    {
        _loading = true;
        try { PopulateAdapters(); }
        finally { _loading = false; }
        _state.RefreshEnvironment();
    }

    private void OnSideChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || SideCombo.SelectedItem is not ComboBoxItem item) return;
        string side = item.Tag as string ?? "right";
        _state.SetVirtualDisplaySide(side);
        ShowFeedback(side == "left" ? "已设为「主屏左侧」，下次连接生效。" : "已设为「主屏右侧」，下次连接生效。", InfoBarSeverity.Informational);
    }

    private void OnAdapterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || AdapterCombo.SelectedItem is not string choice) return;
        _state.SetPreferredAdapter(choice);
    }

    private void OnAutoStartToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var (ok, msg) = _state.SetAutoStart(AutoStartToggle.IsOn);
        ShowFeedback(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeCombo.SelectedItem is not ComboBoxItem item) return;
        string theme = item.Tag as string ?? "system";
        _state.SetTheme(theme);
    }

    private void OnStartMenuShortcutClick(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = ShortcutHelper.CreateStartMenuShortcut(_state.IsIsolated);
        ShowFeedback(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    private void OnDesktopShortcutClick(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = ShortcutHelper.CreateDesktopShortcut(_state.IsIsolated);
        ShowFeedback(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    private void OnFeedbackClosed(InfoBar sender, InfoBarClosedEventArgs args)
        => sender.Visibility = Visibility.Collapsed;
}
