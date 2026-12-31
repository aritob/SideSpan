using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SideSpan.Host.Services;
using SideSpan.Host.ViewModels;

namespace SideSpan.Host.Views;

public sealed partial class GeneralView : UserControl
{
    private readonly HostUiState _state;
    private bool _loading;

    public GeneralView(HostUiState state)
    {
        _state = state;
        InitializeComponent();
        LoadFromState();
    }

    public void LoadFromState()
    {
        _loading = true;
        try
        {
            AutoStartToggle.IsOn = _state.AutoStartEnabled;
            SyncThemeCombo(_state.ThemePreference);
        }
        finally { _loading = false; }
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

    private void OnAutoStartToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var (ok, msg) = _state.SetAutoStart(AutoStartToggle.IsOn);
        if (!ok)
        {
            _loading = true;
            try { AutoStartToggle.IsOn = _state.AutoStartEnabled; }
            finally { _loading = false; }
        }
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
