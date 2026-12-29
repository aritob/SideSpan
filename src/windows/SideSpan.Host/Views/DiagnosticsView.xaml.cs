using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SideSpan.Host.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace SideSpan.Host.Views;

public sealed partial class DiagnosticsView : UserControl
{
    private readonly HostUiState _state;
    private readonly Func<Task> _onExitRequested;
    private nint _ownerHwnd;

    public DiagnosticsView(HostUiState state, Func<Task> onExitRequested)
    {
        _state = state;
        _onExitRequested = onExitRequested;
        InitializeComponent();
        ApplySnapshot(_state.CurrentSnapshot());
        _state.SnapshotChanged += snap => DispatcherQueue.TryEnqueue(() => ApplySnapshot(snap));
    }

    public void SetOwnerWindowHandle(nint hwnd) => _ownerHwnd = hwnd;

    public void ApplySnapshot(HostStatusSnapshot snap)
    {
        EnvironmentDetailsText.Text = snap.EnvironmentDetails;
    }

    private void OnCopyDetailsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(EnvironmentDetailsText.Text);
            Clipboard.SetContent(pkg);
            ShowFeedback("已复制运行环境详情到剪贴板。", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowFeedback($"复制失败：{ex.Message}", InfoBarSeverity.Error);
        }
    }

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
