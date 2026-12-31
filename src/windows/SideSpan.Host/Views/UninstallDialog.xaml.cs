using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SideSpan.Host.Views;

public sealed partial class UninstallDialog : ContentDialog
{
    public UninstallDialog(bool isInstalledEdition)
    {
        InitializeComponent();
        if (isInstalledEdition)
        {
            SummaryText.Text = "将在系统卸载向导中再次确认。取消卸载后，SideSpan 将继续运行并保留开机自启设置。";
            HintText.Text = "卸载向导中可自行选择是否保留个人配置与配对凭据。";
            RemoveDataCheck.Visibility = Visibility.Collapsed;
            PrimaryButtonText = "启动卸载向导";
        }
        else
        {
            SummaryText.Text = "当前为便携版。确认后将安全恢复主屏、停止后台服务、移除开机自启项以及桌面/开始菜单快捷方式。";
            HintText.Text = "完成清理并退出后，直接删除当前便携目录即可彻底移除程序。";
            RemoveDataCheck.Visibility = Visibility.Visible;
            PrimaryButtonText = "清理并退出";
        }
    }

    public bool ShouldRemoveDataDirectory => RemoveDataCheck.IsChecked == true;
}
