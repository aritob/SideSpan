using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SideSpan.Host.Services;
using SideSpan.Host.ViewModels;
using Windows.Storage.Pickers;

namespace SideSpan.Host.Views;

public sealed partial class DiagnosticsView : UserControl
{
    private readonly HostUiState _state;
    private readonly Func<Task> _onExitRequested;
    private readonly Func<bool, Task> _onUninstallRequested;
    private nint _ownerHwnd;

    public DiagnosticsView(HostUiState state, Func<Task> onExitRequested, Func<bool, Task> onUninstallRequested)
    {
        _state = state;
        _onExitRequested = onExitRequested;
        _onUninstallRequested = onUninstallRequested;
        InitializeComponent();
        UninstallDescText.Text = AppLayout.IsInstalledEdition
            ? "安全恢复主屏、清理开机自启与快捷方式，并启动卸载向导移除本程序。"
            : "安全恢复主屏、清理开机自启与快捷方式（便携版清理后可直接删除目录）。";
    }

    public void SetOwnerWindowHandle(nint hwnd) => _ownerHwnd = hwnd;

    private async void OnExportLogsClick(object sender, RoutedEventArgs e)
    {
        if (_state.IsIsolated)
        {
            ShowFeedback("隔离预览模式：不弹出保存对话框。", InfoBarSeverity.Informational);
            return;
        }
        try
        {
            var picker = new FileSavePicker();
            if (_ownerHwnd != 0)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, _ownerHwnd);
            picker.SuggestedFileName = $"sidespan-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.log";
            picker.FileTypeChoices.Add("日志文件", [".log"]);
            var file = await picker.PickSaveFileAsync();
            if (file != null)
            {
                var (ok, msg) = _state.ExportRedactedLogs(file.Path);
                ShowFeedback(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            }
        }
        catch (Exception ex)
        {
            ShowFeedback($"导出失败：{ex.Message}", InfoBarSeverity.Error);
        }
    }

    private void OnOpenDataDirClick(object sender, RoutedEventArgs e)
    {
        if (_state.IsIsolated) return;
        try
        {
            Directory.CreateDirectory(_state.Paths.RootDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_state.Paths.RootDirectory}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowFeedback($"打开目录失败：{ex.Message}", InfoBarSeverity.Error);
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

    private async void OnExitClick(object sender, RoutedEventArgs e)
        => await _onExitRequested();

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
