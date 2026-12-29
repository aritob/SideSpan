using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SideSpan.Host.ViewModels;
using Windows.System;

namespace SideSpan.Host.Views;

public sealed partial class PairingDialog : ContentDialog
{
    private readonly HostUiState _state;

    public PairingDialog(HostUiState state, string? previewPin = null)
    {
        _state = state;
        InitializeComponent();
        DeviceNameBox.Text = _state.LastPairedDeviceName;
        if (!string.IsNullOrEmpty(previewPin))
        {
            PinBox.Text = previewPin;
            DialogFeedback.Severity = InfoBarSeverity.Informational;
            DialogFeedback.Message = "请在 Mac 端确认显示的 4 位数字一致后点击「确认配对」。";
            DialogFeedback.IsOpen = true;
        }
        PrimaryButtonClick += OnPrimaryClicked;
    }

    private void OnPinKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = SubmitInlineAsync();
        }
    }

    private async void OnPrimaryClicked(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            bool ok = await SubmitInlineAsync();
            if (!ok)
                args.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task<bool> SubmitInlineAsync()
    {
        string pin = PinBox.Text.Trim();
        string name = DeviceNameBox.Text.Trim();
        IsPrimaryButtonEnabled = false;
        DialogFeedback.Severity = InfoBarSeverity.Informational;
        DialogFeedback.Message = "正在提交配对码…";
        DialogFeedback.IsOpen = true;
        try
        {
            var (ok, msg) = await _state.SubmitPairingPinAsync(pin, name);
            DialogFeedback.Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Error;
            DialogFeedback.Message = msg;
            DialogFeedback.IsOpen = true;
            return ok;
        }
        finally
        {
            IsPrimaryButtonEnabled = true;
        }
    }
}
