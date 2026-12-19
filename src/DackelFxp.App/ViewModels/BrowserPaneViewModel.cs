using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DackelFxp.App.Converters;
using DackelFxp.App.Services;
using DackelFxp.Core.Browsing;
using DackelFxp.Core.Settings;
using DackelFxp.Core.Sites;
using DackelFxp.Core.Tools;
using DackelFxp.Ftp;
using DackelFxp.Ftp.Protocol;

namespace DackelFxp.App.ViewModels;

/// <summary>One side of the dual-pane browser.</summary>
public sealed partial class BrowserPaneViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly Stack<string> _back = new();
    private List<FileEntryViewModel> _all = [];
    private CancellationTokenSource? _listCts;

    private readonly bool _isLeft;

    public BrowserPaneViewModel(AppServices services, bool isLeft)
    {
        _services = services;
        _isLeft = isLeft;
        Browser = new LocalBrowser();
    }

    public bool IsLeft => _isLeft;
    public string Name => _isLeft ? Lang.T("Links", "Left") : Lang.T("Rechts", "Right");
    /// <summary>"Left: SiteName" for the command line target selection.</summary>
    public string DisplayLabel => $"{Name}: {Title}";

    /// <summary>Set by the main view model: bring the log into view (command output).</summary>
    public Action? ShowLog { get; set; }
    public BrowserPaneViewModel? Other { get; set; }

    /// <summary>Set by the main view model: transfer the given entries to the other pane.</summary>
    public Func<BrowserPaneViewModel, IReadOnlyList<FileEntryViewModel>, bool, Task>? TransferHandler { get; set; }
    public Func<BrowserPaneViewModel, RemoteBrowser, RecursiveListingEntry, bool, Avalonia.Controls.Window, Task>? RecursiveDownloadHandler { get; set; }

    /// <summary>Set by the main view model: upload local paths dropped from the OS file manager.</summary>
    public Func<BrowserPaneViewModel, IReadOnlyList<string>, Task>? ExternalDropHandler { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsRemote), nameof(Site), nameof(Bookmarks), nameof(DisplayLabel), nameof(CustomCommands))]
    public partial IBrowser Browser { get; private set; }

    public string Title => Browser.Title;
    public bool IsRemote => Browser.Site is not null;
    public Site? Site => Browser.Site;
    public IReadOnlyList<Bookmark> Bookmarks => Site?.Bookmarks ?? [];

    [ObservableProperty] public partial string CurrentPath { get; private set; } = "";
    [ObservableProperty] public partial string PathText { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial bool IsActive { get; set; }

    [ObservableProperty]
    public partial string Filter { get; set; } = "";

    partial void OnFilterChanged(string value) => ApplyFilter();

    public BulkObservableCollection<FileEntryViewModel> Items { get; } = [];
    public IReadOnlyList<FileEntryViewModel> AllEntries => _all;
    /// <summary>Set by the view: reads the current selection directly from the list control.</summary>
    public Func<IReadOnlyList<FileEntryViewModel>>? SelectionSource { get; set; }

    /// <summary>Selected entries (always the live state of the list, never a stale copy).</summary>
    public IReadOnlyList<FileEntryViewModel> Selection => SelectionSource?.Invoke() ?? [];

    public IReadOnlyList<Site> Sites => _services.Sites.Sites.OrderBy(s => s.Group).ThenBy(s => s.Name).ToList();
    public IReadOnlyList<CustomCommand> CustomCommands =>
        _services.Settings.Current.CustomCommands.Where(c => c.SiteId is null || c.SiteId == Site?.Id).ToList();

    /// <summary>Re-evaluates texts after a language switch.</summary>
    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(DisplayLabel));
        OnPropertyChanged(nameof(Title));
        if (CurrentPath.Length == 0 && !IsRemote) PathText = Lang.T("Laufwerke", "Drives");
        UpdateStatus();
    }

    public void NotifySitesChanged()
    {
        OnPropertyChanged(nameof(Sites));
        OnPropertyChanged(nameof(CustomCommands));
        OnPropertyChanged(nameof(Bookmarks));
    }

    // ---------------------------------------------------------------- navigation

    public async Task InitializeLocalAsync(string? path)
    {
        Browser = new LocalBrowser();
        var start = !string.IsNullOrEmpty(path) && Directory.Exists(path) ? path : await Browser.GetHomeAsync(default);
        await LoadAsync(start, pushHistory: false);
    }

    [RelayCommand]
    public async Task ConnectAsync(Site site)
    {
        Browser = new RemoteBrowser(_services.Connections, site);
        _back.Clear();
        _all = [];
        Items.Clear();
        CurrentPath = "";
        PathText = "";
        await RunAsync(Lang.T($"Verbinde mit {site.DisplayName}...", $"Connecting to {site.DisplayName}..."), async ct =>
        {
            var home = await Browser.GetHomeAsync(ct);
            await LoadCoreAsync(home, ct);
        });
        if (Other is { IsRemote: false } other && !string.IsNullOrWhiteSpace(site.LocalPath) && Directory.Exists(site.LocalPath))
            await other.NavigateAsync(site.LocalPath);
        NotifySitesChanged();
    }

    [RelayCommand]
    private async Task ConnectLocalAsync()
    {
        if (Browser is RemoteBrowser remote) await remote.DisconnectAsync();
        _back.Clear();
        await InitializeLocalAsync(_services.Settings.Current.LastLocalPath);
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (Browser is not RemoteBrowser remote) return;
        await remote.DisconnectAsync();
        _services.Log.AddInfo(remote.Title, Lang.T("Getrennt", "Disconnected"));
        await ConnectLocalAsync();
    }

    public Task NavigateAsync(string path) => LoadAsync(path, pushHistory: true);

    [RelayCommand]
    private Task NavigateToPathTextAsync() => NavigateAsync(PathText.Trim());

    [RelayCommand]
    public Task RefreshAsync() => LoadAsync(CurrentPath, pushHistory: false);

    [RelayCommand]
    private Task UpAsync() => NavigateAsync(Browser.GetParent(CurrentPath));

    [RelayCommand]
    private async Task HomeAsync()
    {
        var home = await Browser.GetHomeAsync(default);
        await NavigateAsync(home);
    }

    [RelayCommand]
    private async Task BackAsync()
    {
        if (_back.Count == 0) return;
        await LoadAsync(_back.Pop(), pushHistory: false);
    }

    [RelayCommand]
    public async Task OpenAsync(FileEntryViewModel? entry)
    {
        if (entry is null) return;
        if (entry.IsDirectory || (entry.IsLink && IsRemote))
        {
            await NavigateAsync(entry.IsDrive ? entry.Name : Browser.Combine(CurrentPath, entry.Name));
            return;
        }
        // Double-click on a file transfers it, like FlashFXP.
        await TransferAsync([entry], startNow: true);
    }

    [RelayCommand]
    private Task GoToBookmarkAsync(Bookmark bookmark) => NavigateAsync(bookmark.RemotePath);

    [RelayCommand]
    private async Task AddBookmarkAsync()
    {
        if (Site is not { } site) return;
        var name = await _services.Dialogs.PromptAsync(Lang.T("Lesezeichen", "Bookmark"), Lang.T("Name des Lesezeichens:", "Bookmark name:"), FtpPath.GetName(CurrentPath));
        if (string.IsNullOrWhiteSpace(name)) return;
        site.Bookmarks.Add(new Bookmark { Name = name, RemotePath = CurrentPath, LocalPath = Other is { IsRemote: false } o ? o.CurrentPath : null });
        if (!site.IsTemporary) _services.Sites.AddOrUpdate(site);
        OnPropertyChanged(nameof(Bookmarks));
    }

    private Task LoadAsync(string path, bool pushHistory) => RunAsync(null, async ct =>
    {
        var previous = CurrentPath;
        await LoadCoreAsync(path, ct);
        if (pushHistory && previous != CurrentPath && previous.Length > 0) _back.Push(previous);
    });

    private async Task LoadCoreAsync(string path, CancellationToken ct)
    {
        var (actual, entries) = Browser is RemoteBrowser { Site.IsSftp: true } sftp
            ? await LoadSftpAsync(sftp, path, ct) : await Browser.ListAsync(path, ct);
        ct.ThrowIfCancellationRequested();
        var isDriveList = !IsRemote && actual.Length == 0;
        _all = entries.Select(e => new FileEntryViewModel(e, isDriveList)).ToList();
        CurrentPath = actual;
        PathText = actual.Length == 0 ? Lang.T("Laufwerke", "Drives") : actual;
        if (!IsRemote && actual.Length > 0) _services.Settings.Current.LastLocalPath = actual;
        ApplyFilter();

        if (isDriveList)
            foreach (var drive in _all)
                _ = LoadDriveDetailsAsync(drive, ct);
    }

    private static async Task LoadDriveDetailsAsync(FileEntryViewModel drive, CancellationToken ct)
    {
        try
        {
            var details = await LocalBrowser.GetDriveDetailsAsync(drive.Name).WaitAsync(ct);
            if (!ct.IsCancellationRequested) drive.SetDriveDetails(details);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task<(string Path, IReadOnlyList<BrowserEntry> Entries)> LoadSftpAsync(RemoteBrowser browser, string path, CancellationToken ct)
    {
        if (path.Length > 0) path = browser.Combine(CurrentPath, path);
        var loading = true;
        ShowCount(0);
        try { return await browser.ListAsync(path, new Progress<int>(ShowCount), ct); }
        finally { loading = false; }

        void ShowCount(int count)
        {
            if (loading && !ct.IsCancellationRequested)
                StatusText = Lang.T($"Lade Ordner… {count:N0} Einträge empfangen", $"Loading folder… {count:N0} entries received");
        }
    }

    /// <summary>
    /// Type-ahead like in a file manager: the first entry whose name starts with <paramref name="typed"/>,
    /// searched from <paramref name="current"/> on. Repeating one letter ("aaa") steps through the entries starting with it.
    /// </summary>
    public FileEntryViewModel? FindByPrefix(string typed, FileEntryViewModel? current)
    {
        if (typed.Length == 0 || Items.Count == 0) return null;
        var repeated = typed.All(c => char.ToUpperInvariant(c) == char.ToUpperInvariant(typed[0]));
        var prefix = repeated ? typed[..1] : typed;
        var start = current is null ? -1 : Items.IndexOf(current);
        // A new letter jumps to the next match; further letters refine the current one.
        var offset = repeated ? 1 : 0;
        for (var i = 0; i < Items.Count; i++)
        {
            var entry = Items[((start < 0 ? 0 : start + offset) + i) % Items.Count];
            if (entry.Name.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase)) return entry;
        }
        return null;
    }

    /// <summary>Re-sorts the current listing (e.g. after "sort links on top" changed).</summary>
    public void Resort() => ApplyFilter();

    private void ApplyFilter()
    {
        var filter = Filter.Trim();
        var rule = filter.Length == 0 ? null : new Core.Rules.SkipRule { Pattern = filter.Contains('*') || filter.Contains('?') ? filter : $"*{filter}*" };
        Items.ReplaceAll(_all.Where(e => rule is null || e.IsDirectory || rule.Matches(e.Name, false))
            .OrderBy(e => e.SortGroup).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase));
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        var files = _all.Count(e => !e.IsDirectory);
        var dirs = _all.Count - files;
        var size = Formats.Bytes(_all.Where(e => !e.IsDirectory).Sum(e => e.Entry.Size));
        StatusText = Lang.T($"{dirs} Ordner, {files} Dateien, {size}", $"{dirs} folders, {files} files, {size}");
    }

    // ---------------------------------------------------------------- file operations

    [RelayCommand]
    private async Task MakeDirectoryAsync()
    {
        var name = await _services.Dialogs.PromptAsync(Lang.T("Neuer Ordner", "New folder"), Lang.T("Name des neuen Ordners:", "Name of the new folder:"));
        if (string.IsNullOrWhiteSpace(name)) return;
        await RunAsync(null, async ct =>
        {
            await Browser.CreateDirectoryAsync(Browser.Combine(CurrentPath, name.Trim()), ct);
            await LoadCoreAsync(CurrentPath, ct);
        });
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        var selected = Selection.Where(e => !e.IsDrive).ToList();
        if (selected.Count == 0) return;
        var what = selected.Count == 1 ? $"'{selected[0].Name}'" : Lang.T($"{selected.Count} Einträge", $"{selected.Count} entries");
        if (!await _services.Dialogs.ConfirmAsync(Lang.T("Löschen", "Delete"), Lang.T($"{what} wirklich löschen? Ordner werden mit Inhalt gelöscht.", $"Really delete {what}? Folders are deleted including their contents."))) return;
        await RunAsync(Lang.T($"Lösche {what}...", $"Deleting {what}..."), async ct =>
        {
            foreach (var entry in selected)
                await Browser.DeleteAsync(Browser.Combine(CurrentPath, entry.Name), entry.IsDirectory, ct);
            await LoadCoreAsync(CurrentPath, ct);
        });
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        if (Selection.FirstOrDefault() is not { IsDrive: false } entry) return;
        var name = await _services.Dialogs.PromptAsync(Lang.T("Umbenennen", "Rename"), Lang.T($"Neuer Name für '{entry.Name}':", $"New name for '{entry.Name}':"), entry.Name);
        if (string.IsNullOrWhiteSpace(name) || name == entry.Name) return;
        await RunAsync(null, async ct =>
        {
            await Browser.RenameAsync(Browser.Combine(CurrentPath, entry.Name), Browser.Combine(CurrentPath, name.Trim()), ct);
            await LoadCoreAsync(CurrentPath, ct);
        });
    }

    [RelayCommand]
    private async Task ChmodAsync()
    {
        if (Browser is not RemoteBrowser remote || Selection.Count == 0) return;
        var current = Selection[0].Permissions;
        var mode = await _services.Dialogs.PromptAsync("CHMOD", Lang.T($"Rechte (oktal) für {Selection.Count} Einträge, aktuell {current}:", $"Permissions (octal) for {Selection.Count} entries, currently {current}:"), PermissionsToOctal(current));
        if (string.IsNullOrWhiteSpace(mode)) return;
        var targets = Selection.ToList();
        await RunAsync(null, async ct =>
        {
            foreach (var entry in targets)
                await remote.SetPermissionsAsync(Browser.Combine(CurrentPath, entry.Name), mode.Trim(), ct);
            await LoadCoreAsync(CurrentPath, ct);
        });
    }

    internal static string PermissionsToOctal(string perms)
    {
        if (perms.Length < 10) return "755";
        int Digit(int o) => (perms[o] != '-' ? 4 : 0) + (perms[o + 1] != '-' ? 2 : 0) + (perms[o + 2] is not '-' and not 'S' and not 'T' ? 1 : 0);
        return $"{Digit(1)}{Digit(4)}{Digit(7)}";
    }

    [RelayCommand]
    private Task SearchRecursivelyAsync()
    {
        if (Browser is not RemoteBrowser remote) return Task.CompletedTask;
        var path = CurrentPath;
        return RunAsync(Lang.T("Rekursive Liste wird geladen…", "Loading recursive listing…"), async ct =>
        {
            var listing = await remote.ListRecursivelyAsync(path, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(Browser, remote)) return;
            var title = Lang.T($"Rekursive Suche – {remote.Title}", $"Recursive search – {remote.Title}");
            var window = new DackelFxp.App.Views.Dialogs.RecursiveListingWindow(title, listing,
                folder => ReferenceEquals(Browser, remote) ? NavigateAsync(folder) : Task.CompletedTask,
                (file, start, owner) => RecursiveDownloadHandler?.Invoke(this, remote, file, start, owner) ?? Task.CompletedTask);
            if (_services.Dialogs.Owner is { } parent) window.Show(parent);
            else window.Show();
            UpdateStatus();
        });
    }

    [RelayCommand]
    private async Task RawCommandAsync()
    {
        if (Browser is not RemoteBrowser remote) return;
        var command = await _services.Dialogs.PromptAsync(Lang.T("Befehl senden", "Send command"), Lang.T("FTP-Befehl (z. B. SITE WHO):", "FTP command (e.g. SITE WHO):"));
        if (string.IsNullOrWhiteSpace(command)) return;
        await SendCommandsAsync([command.Trim()]);
    }

    [RelayCommand]
    private async Task RunCustomCommandAsync(CustomCommand command)
    {
        if (Browser is not RemoteBrowser remote) return;
        var directory = CurrentPath;
        var file = Selection.FirstOrDefault()?.Name;
        // Without a selection %p is the current folder: never delete or rename that by accident.
        if (file is null && command.ChangesSelectedEntry)
        {
            await _services.Dialogs.ShowMessageAsync(command.Name, Lang.T("Bitte zuerst einen Eintrag auswählen.", "Please select an entry first."));
            return;
        }
        string? parameter = null;
        if (command.AskForParameter)
        {
            parameter = await _services.Dialogs.PromptAsync(command.Name, "Parameter (%1):");
            if (parameter is null) return;
        }
        if (!ReferenceEquals(Browser, remote) || CurrentPath != directory) return;
        var lines = command.Expand(directory, file, remote.Title, parameter).ToList();
        await SendCommandsAsync(lines);
    }

    /// <summary>
    /// Sends raw commands over this pane's site. Commands and server replies are written to the
    /// log by the connection itself, so the log is brought into view instead of a separate window.
    /// Does not cancel a running listing (unlike <see cref="RunAsync"/>).
    /// </summary>
    public async Task SendCommandsAsync(IReadOnlyList<string> commands)
    {
        if (Browser is not RemoteBrowser remote || commands.Count == 0) return;
        if (commands.Count == 1 && commands[0].Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            is [var verb, "-AR"] && verb.Equals("LIST", StringComparison.OrdinalIgnoreCase))
        {
            await SearchRecursivelyAsync();
            return;
        }
        if (remote.Site.IsSftp && commands.Count == 1 && FtpCommandReference.IsSftpListing(commands[0]))
        {
            await RefreshAsync();
            return;
        }
        ShowLog?.Invoke();
        // A lone change of directory is meant for the pane; every command starts in the folder it shows.
        if (!remote.Site.IsSftp && commands.Count == 1 && FtpClient.IsChangeDirectoryCommand(commands[0]))
        {
            var argument = commands[0].Trim()[FtpClient.CommandVerb(commands[0]).Length..].Trim();
            if (FtpClient.CommandVerb(commands[0]) is "CDUP" or "XCUP") await NavigateAsync(remote.GetParent(CurrentPath));
            else if (argument.Length > 0) await NavigateAsync(remote.Combine(CurrentPath, argument));
            return;
        }
        var directory = CurrentPath;
        try
        {
            var output = await remote.ExecuteAsync(commands, directory, CancellationToken.None);
            if (commands.Any(FtpClient.IsListingCommand))
                _services.Dialogs.ShowText(Lang.T("Listenausgabe", "Listing output"), string.Join(Environment.NewLine, output));
        }
        catch (Exception ex) when (ex is FtpException or IOException or InvalidOperationException or ArgumentException)
        {
            _services.Log.AddError(Title, ex.Message);
        }
        // Also after an error: earlier commands of the sequence may have worked.
        if (commands.Any(FtpCommandReference.MayChangeFolder) && ReferenceEquals(Browser, remote) && CurrentPath == directory)
            await RefreshAsync();
    }

    [RelayCommand]
    private Task TransferSelectedAsync() => TransferAsync(Selection.ToList(), startNow: true);

    [RelayCommand]
    private Task QueueSelectedAsync() => TransferAsync(Selection.ToList(), startNow: false);

    public Task TransferAsync(IReadOnlyList<FileEntryViewModel> entries, bool startNow) =>
        entries.Count == 0 || TransferHandler is null ? Task.CompletedTask : TransferHandler(this, entries, startNow);

    /// <summary>Selects entries that differ from the other pane (after compare).</summary>
    public IReadOnlyList<FileEntryViewModel> DifferentEntries() =>
        Items.Where(e => e.Compare is CompareStatus.OnlyLeft or CompareStatus.OnlyRight or CompareStatus.Different or CompareStatus.Newer).ToList();

    [RelayCommand]
    private async Task ViewEditAsync()
    {
        if (Selection.FirstOrDefault() is not { IsDirectory: false } entry) return;
        var path = Browser.Combine(CurrentPath, entry.Name);
        if (Browser is not RemoteBrowser remote)
        {
            OpenWithShell(path);
            return;
        }

        if (!EntryName.IsSafeLocal(entry.Name))
        {
            await _services.Dialogs.ShowMessageAsync(Lang.T("Anzeigen/Bearbeiten", "View/Edit"),
                Lang.T("Dieser Dateiname vom Server ist lokal nicht sicher verwendbar.", "This file name from the server cannot be used safely on this computer."));
            return;
        }
        var tempDir = Path.Combine(Path.GetTempPath(), "dackelfxp", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        var local = Path.Combine(tempDir, entry.Name);
        var site = remote.Site;
        var completed = false;
        await RunAsync(null, async ct =>
        {
            ShowProgress(0, 0);
            await using var conn = await _services.Connections.RentAsync(site, ct);
            await using (var fs = File.Create(local))
            {
                var progress = new PreviewDownloadProgress();
                var lastSample = Stopwatch.GetTimestamp();
                long lastBytes = 0;
                var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) =>
                {
                    var now = Stopwatch.GetTimestamp();
                    var bytes = progress.BytesReceived;
                    var bytesPerSecond = (bytes - lastBytes) / Stopwatch.GetElapsedTime(lastSample, now).TotalSeconds;
                    ShowProgress(bytes, bytesPerSecond);
                    lastBytes = bytes;
                    lastSample = now;
                });
                try { await conn.Client.DownloadAsync(path, fs, progress: progress, ct: ct); }
                finally { timer.Stop(); }
            }
            ct.ThrowIfCancellationRequested();
            completed = true;
            StatusText = Lang.T($"Öffne {entry.Name}…", $"Opening {entry.Name}…");

            void ShowProgress(long bytes, double bytesPerSecond)
            {
                if (ct.IsCancellationRequested || completed || !IsBusy) return;
                var amount = entry.Size > 0 && bytes <= entry.Size
                    ? $"{Formats.Bytes(bytes)} / {Formats.Bytes(entry.Size)}" : Formats.Bytes(bytes);
                var rate = bytesPerSecond > 0 ? Formats.Speed(bytesPerSecond) : $"{Formats.Bytes(0)}/s";
                StatusText = Lang.T($"Lade zum Anzeigen… {amount} · {rate} · {entry.Name}",
                    $"Downloading to open… {amount} · {rate} · {entry.Name}");
            }
        });
        if (!completed)
        {
            try { File.Delete(local); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return;
        }
        OpenWithShell(local);
        WatchForUpload(site, local, path);
        UpdateStatus();
    }

    private sealed class PreviewDownloadProgress : IProgress<long>
    {
        private long _bytesReceived;
        public long BytesReceived => Interlocked.Read(ref _bytesReceived);
        public void Report(long bytes) => Interlocked.Exchange(ref _bytesReceived, bytes);
    }

    private void WatchForUpload(Site site, string local, string remotePath)
    {
        var watcher = new FileSystemWatcher(Path.GetDirectoryName(local)!, Path.GetFileName(local))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        var pending = 0;
        watcher.Changed += (_, _) =>
        {
            if (Interlocked.Exchange(ref pending, 1) == 1) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
            {
                await Task.Delay(500);
                try
                {
                    if (!await _services.Dialogs.ConfirmAsync(Lang.T("Datei geändert", "File changed"),
                            Lang.T($"'{Path.GetFileName(local)}' wurde geändert. Auf {site.DisplayName} hochladen?", $"'{Path.GetFileName(local)}' was changed. Upload to {site.DisplayName}?")))
                        return;
                    await RunAsync(Lang.T($"Lade {Path.GetFileName(local)} hoch...", $"Uploading {Path.GetFileName(local)}..."), async ct =>
                    {
                        await using var conn = await _services.Connections.RentAsync(site, ct);
                        await using var fs = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        await conn.Client.UploadAsync(fs, remotePath, ct: ct);
                        if (IsRemote && Site?.Id == site.Id) await LoadCoreAsync(CurrentPath, ct);
                    });
                }
                finally
                {
                    Volatile.Write(ref pending, 0);
                }
            });
        };
        _watchers.Add(watcher);
    }

    private readonly List<FileSystemWatcher> _watchers = [];

    private void OpenWithShell(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _services.Log.AddError(Lang.T("Lokal", "Local"), Lang.T($"Kann '{path}' nicht öffnen: {ex.Message}", $"Cannot open '{path}': {ex.Message}"));
        }
    }

    [RelayCommand]
    private void VerifySfv()
    {
        if (IsRemote) return;
        var sfv = Selection.FirstOrDefault(e => e.Name.EndsWith(".sfv", StringComparison.OrdinalIgnoreCase))
                  ?? _all.FirstOrDefault(e => e.Name.EndsWith(".sfv", StringComparison.OrdinalIgnoreCase));
        if (sfv is null)
        {
            _ = _services.Dialogs.ShowMessageAsync(Lang.T("SFV prüfen", "Verify SFV"), Lang.T("Keine .sfv-Datei in diesem Ordner.", "No .sfv file in this folder."));
            return;
        }
        _ = RunAsync(Lang.T("Prüfe SFV...", "Verifying SFV..."), async ct =>
        {
            var results = await Task.Run(() => SfvVerifier.Verify(Browser.Combine(CurrentPath, sfv.Name)), ct);
            var lines = results.Select(r => $"{r.Status,-8} {r.FileName}" + (r.Actual is { } a && r.Status == SfvStatus.Bad ? Lang.T($"  (erwartet {r.Expected:X8}, ist {a:X8})", $"  (expected {r.Expected:X8}, got {a:X8})") : ""));
            var ok = results.Count(r => r.Status == SfvStatus.Ok);
            var bad = results.Count(r => r.Status == SfvStatus.Bad);
            var missing = results.Count(r => r.Status == SfvStatus.Missing);
            var summary = Lang.T($"{ok} OK, {bad} fehlerhaft, {missing} fehlen", $"{ok} OK, {bad} bad, {missing} missing");
            _services.Dialogs.ShowText($"SFV: {sfv.Name}", summary + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, lines));
        });
    }

    // ---------------------------------------------------------------- helpers

    private async Task RunAsync(string? busyText, Func<CancellationToken, Task> action)
    {
        _listCts?.Cancel();
        var cts = new CancellationTokenSource();
        _listCts = cts;
        IsBusy = true;
        if (busyText is not null) StatusText = busyText;
        try
        {
            await action(cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is FtpException or IOException or UnauthorizedAccessException or InvalidOperationException
                                       or System.Security.SecurityException or ArgumentException)
        {
            StatusText = Lang.T("Fehler: ", "Error: ") + ex.Message;
            _services.Log.AddError(Title, ex.Message);
        }
        finally
        {
            if (_listCts == cts) IsBusy = false;
        }
    }
}
