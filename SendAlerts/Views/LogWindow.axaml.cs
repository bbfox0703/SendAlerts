using System;
using System.Collections.Specialized;
using Avalonia.Controls;
using SendAlerts.ViewModels;

namespace SendAlerts.Views;

public partial class LogWindow : Window
{
    private readonly LogViewModel _viewModel;
    private readonly ListBox? _listBox;

    public LogWindow()
    {
        InitializeComponent();
        _viewModel = new LogViewModel();
        DataContext = _viewModel;

        _listBox = this.FindControl<ListBox>("LogListBox");
        _viewModel.LogEntries.CollectionChanged += OnLogEntriesChanged;
    }

    private void OnLogEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel.AutoScroll && _viewModel.LogEntries.Count > 0)
        {
            _listBox?.ScrollIntoView(_viewModel.LogEntries[^1]);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        // LogEntries is static and would keep every closed window alive
        _viewModel.LogEntries.CollectionChanged -= OnLogEntriesChanged;
        base.OnClosed(e);
    }
}
