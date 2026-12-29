using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SideSpan.Core.Update;
using SideSpan.Host.Services;
using SideSpan.Host.ViewModels;

namespace SideSpan.Host.Views;

public sealed partial class AboutView : UserControl
{
    private readonly HostUiState _state;
    private readonly Func<bool, Task> _onUninstallRequested;
    private bool _checkingUpdate;

    public AboutView(HostUiState state, Func<bool, Task> onUninstallRequested)
    {
        _state = state;
        _onUninstallRequested = onUninstallRequested;
        InitializeComponent();
        VersionText.Text = _state.AppVersionText;
        UninstallDescText.Text = AppLayout.IsInstalledEdition
            ? "安全恢复主屏、清理开机自启与快捷方式，并启动卸载向导移除本程序。"
            : "安全恢复主屏、清理开机自启与快捷方式（便携版清理后可直接删除目录）。";
    }

    public string VersionLabel => VersionText.Text;

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_checkingUpdate) return;
        _checkingUpdate = true;
        CheckUpdateBtn.IsEnabled = false;
        CheckUpdateBtn.Content = "检查中…";
        try
        {
            var res = await _state.CheckForUpdatesAsync();
            if (res.Status == UpdateCheckStatus.UpdateAvailable)
            {
                var dlg = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
                    Title = $"发现新版本 {res.LatestVersion}",
                    PrimaryButtonText = "打开发布页",
                    CloseButtonText = "稍后",
                    DefaultButton = ContentDialogButton.Primary,
                    Content = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(res.ReleaseNotes)
                            ? res.Message
                            : $"{res.Message}\n\n{res.ReleaseNotes}",
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 420
                    }
                };
                var ans = await dlg.ShowAsync();
                if (ans == ContentDialogResult.Primary && UpdateChecker.IsAllowedReleaseUrl(res.ReleaseUrl))
                {
                    Process.Start(new ProcessStartInfo(res.ReleaseUrl!) { UseShellExecute = true });
                }
            }
            else if (res.Status == UpdateCheckStatus.UpToDate)
            {
                ShowFeedback(res.Message, InfoBarSeverity.Success);
            }
            else
            {
                ShowFeedback(res.Message, InfoBarSeverity.Warning);
            }
        }
        finally
        {
            _checkingUpdate = false;
            CheckUpdateBtn.Content = "检查更新";
            CheckUpdateBtn.IsEnabled = true;
        }
    }

    private async void OnUninstallClick(object sender, RoutedEventArgs e)
    {
        var dialog = new UninstallDialog(AppLayout.IsInstalledEdition) { XamlRoot = XamlRoot };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
            return;

        if (_state.IsIsolated)
        {
            ShowFeedback("隔离预览模式：不执行真实卸载操作。", InfoBarSeverity.Informational);
            return;
        }

        await _onUninstallRequested(dialog.ShouldRemoveDataDirectory);
    }

    private void ShowFeedback(string message, InfoBarSeverity severity)
    {
        FeedbackBar.Message = message;
        FeedbackBar.Severity = severity;
        FeedbackBar.Visibility = Visibility.Visible;
        FeedbackBar.IsOpen = true;
    }

    private void OnFeedbackClosed(InfoBar sender, InfoBarClosedEventArgs args)
        => sender.Visibility = Visibility.Collapsed;
}
