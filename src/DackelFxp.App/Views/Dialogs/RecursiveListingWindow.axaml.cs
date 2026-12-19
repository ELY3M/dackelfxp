using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DackelFxp.App.ViewModels;
using DackelFxp.Core.Browsing;

namespace DackelFxp.App.Views.Dialogs;

public partial class RecursiveListingWindow : Window
{
    private readonly Func<string, Task>? _navigate;
    private readonly Func<RecursiveListingEntry, bool, Window, Task>? _download;
    private RecursiveListingEntry? _contextFile;
    private bool _opening;

    public RecursiveListingWindow() => InitializeComponent();

    public RecursiveListingWindow(string title, RecursiveListingResult output, Func<string, Task> navigate,
        Func<RecursiveListingEntry, bool, Window, Task> download) : this()
    {
        Title = title;
        _navigate = navigate;
        _download = download;
        DataContext = new RecursiveListingViewModel(output);
        Opened += (_, _) => SearchBox.Focus();
    }

    private void ShowFileActions(object? sender, ContextRequestedEventArgs e)
    {
        if (_opening || _download is null) return;

        var row = (e.Source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        var entry = e.TryGetPosition(ResultList, out _) ? row?.DataContext : ResultList.SelectedItem;
        if (entry is not RecursiveListingEntry { IsDirectory: false } file) return;

        ResultList.SelectedItem = file;
        _contextFile = file;
        ((ContextMenu)Resources["FileActions"]!).Open(ResultList);
        e.Handled = true;
    }

    private async void DownloadFile(object? sender, RoutedEventArgs e) => await DownloadAsync(startNow: true);
    private async void QueueFile(object? sender, RoutedEventArgs e) => await DownloadAsync(startNow: false);

    private async Task DownloadAsync(bool startNow)
    {
        if (_opening || _download is null || _contextFile is not { } file) return;
        _opening = true;
        try { await _download(file, startNow, this); }
        finally { _opening = false; }
    }

    private async void OpenDoubleTappedFolder(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Avalonia.Visual visual ||
            visual.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not RecursiveListingEntry { IsDirectory: true } folder)
            return;

        e.Handled = true;
        await NavigateAsync(folder.Path);
    }

    private async void OpenSelectedFolder(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ResultList.SelectedItem is not RecursiveListingEntry { IsDirectory: true } folder)
            return;

        e.Handled = true;
        await NavigateAsync(folder.Path);
    }

    private async Task NavigateAsync(string path)
    {
        if (_opening || _navigate is null) return;
        _opening = true;
        try { await _navigate(path); }
        finally { _opening = false; }
    }
}
