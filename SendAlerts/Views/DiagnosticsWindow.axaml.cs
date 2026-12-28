using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using SendAlerts.Services;
using Serilog;

namespace SendAlerts.Views;

public partial class DiagnosticsWindow : Window
{
    public DiagnosticsWindow()
    {
        InitializeComponent();

        var reportBox = this.FindControl<TextBox>("ReportTextBox");
        if (reportBox is not null)
            reportBox.Text = DiagnosticsReport.Generate();
    }

    private async void OnCopyAllClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var reportBox = this.FindControl<TextBox>("ReportTextBox");
            if (reportBox?.Text is { } text && Clipboard is { } clipboard)
                await clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[DiagnosticsWindow] Failed to copy to clipboard");
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}
