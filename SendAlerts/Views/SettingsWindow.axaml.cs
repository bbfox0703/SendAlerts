using System;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using SendAlerts.ViewModels;
using Serilog;

namespace SendAlerts.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
    }

    public SettingsWindow(SettingsViewModel viewModel) : this()
    {
        DataContext = viewModel;

        viewModel.OnSaved += () => Close(true);
        viewModel.OnCancelled += () => Close(false);

        // 處理複製到剪貼簿的請求
        viewModel.CopyToClipboardRequested += async (text) =>
        {
            try
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard == null)
                {
                    Log.Warning("[SettingsWindow] Clipboard is not available");
                    return false;
                }
                await clipboard.SetTextAsync(text);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[SettingsWindow] Failed to copy to clipboard");
                return false;
            }
        };
    }
}
