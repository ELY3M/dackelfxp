using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DackelFxp.App.Services;
using DackelFxp.App.Views.Dialogs;
using DackelFxp.Core.Browsing;
using DackelFxp.Core.Queue;
using DackelFxp.Core.Settings;
using DackelFxp.Core.Sites;
using DackelFxp.Core.Tools;
using DackelFxp.Ftp;
using DackelFxp.Ftp.Protocol;

namespace DackelFxp.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly AppServices _services;

    public MainWindowViewModel(AppServices services)
    {
        _services = services;
        Left = new BrowserPaneViewModel(services, isLeft: true) { TransferHandler = TransferAsync, ExternalDropHandler = UploadDroppedAsync };
        Right = new BrowserPaneViewModel(services, isLeft: false) { TransferHandler = TransferAsync, ExternalDropHandler = UploadDroppedAsync };
        Left.Other = Right;
        Right.Other = Left;
        Left.RecursiveDownloadHandler = Right.RecursiveDownloadHandler = DownloadFromListingAsync;
        Left.IsActive = true;
        Left.ShowLog = Right.ShowLog = () => BottomTabIndex = 1;
        Queue = new QueueViewModel(services);
        Log = new LogViewModel(services);
        Statistics = new StatisticsViewModel(services);
        CommandBar = new CommandBarViewModel(services, Left, Right);
        // Posted: the request comes from a dialog that is still closing. Closing the main window from within
        // leaves the application running without a window.
        Updates = new UpdateViewModel(services) { RestartRequested = () => Dispatcher.UIThread.Post(() => CloseRequested?.Invoke()) };
        foreach (var pane in CommandBar.Targets)
            pane.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(BrowserPaneViewModel.CustomCommands)) RefreshCommandMenu();
            };

        Lang.Changed += () => Dispatcher.UIThread.Post(OnLanguageChanged);

        services.Sites.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            Left.NotifySitesChanged();
            Right.NotifySitesChanged();
            OnPropertyChanged(nameof(Sites));
        });
        services.Engine.QueueCompleted += () => Dispatcher.UIThread.Post(OnQueueCompleted);
        services.Engine.ItemFailed += (item, ex) => services.Log.AddError("Queue", $"{item.Name}: {ex.Message}");
        services.Scheduler.Triggered += entry => Dispatcher.UIThread.Post(() => OnSchedule(entry));
    }

    public BrowserPaneViewModel Left { get; }
    public BrowserPaneViewModel Right { get; }
    public QueueViewModel Queue { get; }
    public LogViewModel Log { get; }
    public StatisticsViewModel Statistics { get; }
    public CommandBarViewModel CommandBar { get; }
    public UpdateViewModel Updates { get; }

    /// <summary>0 = queue, 1 = log.</summary>
    [ObservableProperty] public partial int BottomTabIndex { get; set; }

    public bool IsGerman => Lang.German;
    public IReadOnlyList<Site> Sites => _services.Sites.Sites.OrderBy(s => s.Group).ThenBy(s => s.Name).ToList();

    public BrowserPaneViewModel ActivePane => Left.IsActive ? Left : Right;

    private BrowserPaneViewModel? CommandPane => ActivePane.IsRemote ? ActivePane
        : ActivePane.Other is { IsRemote: true } other ? other : null;

    public IReadOnlyList<FtpCommandInfo> BuiltInCommands => CommandPane?.Site?.Protocol switch
    {
        SiteProtocol.Sftp => FtpCommandReference.MenuEntries.Where(entry => FtpCommandReference.IsSftpListing(entry.Command)).ToList(),
        SiteProtocol.Ftp => FtpCommandReference.MenuEntries,
        _ => [],
    };

    public IReadOnlyList<CustomCommand> SavedMenuCommands => CommandPane is { } pane
        ? pane.CustomCommands.Where(command => pane.Site?.IsSftp != true || FtpCommandReference.IsSftpListing(command.Commands)).ToList()
        : [];

    public bool HasBuiltInCommands => BuiltInCommands.Count != 0;
    public bool HasSavedMenuCommands => SavedMenuCommands.Count != 0;
    public string CommandMenuTarget => CommandPane is { } pane
        ? Lang.T($"Befehle für {pane.Title}", $"Commands for {pane.Title}")
        : Lang.T("Keine Site verbunden", "No site connected");

    /// <summary>Raised when the app should close (e.g. after the queue finished).</summary>
    public event Action? CloseRequested;

    public void Activate(BrowserPaneViewModel pane)
    {
        Left.IsActive = pane == Left;
        Right.IsActive = pane == Right;
        OnPropertyChanged(nameof(ActivePane));
        RefreshCommandMenu();
    }

    private void RefreshCommandMenu()
    {
        OnPropertyChanged(nameof(BuiltInCommands));
        OnPropertyChanged(nameof(SavedMenuCommands));
        OnPropertyChanged(nameof(HasBuiltInCommands));
        OnPropertyChanged(nameof(HasSavedMenuCommands));
        OnPropertyChanged(nameof(CommandMenuTarget));
    }

    public async Task InitializeAsync()
    {
        if (_services.Sites.UsesMasterPassword && !await UnlockAsync())
        {
            CloseRequested?.Invoke();
            return;
        }

        FileEntryViewModel.SortLinksOnTop = _services.Settings.Current.SortLinksOnTop;
        var lastLocal = _services.Settings.Current.LastLocalPath;
        await Left.InitializeLocalAsync(lastLocal);
        await Right.InitializeLocalAsync(lastLocal);
        Left.NotifySitesChanged();
        Right.NotifySitesChanged();
        OnPropertyChanged(nameof(Sites));

        try
        {
            if (File.Exists(_services.Paths.QueueFile)) _services.Queue.Load(_services.Paths.QueueFile);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            _services.Log.AddError("Queue", Lang.T("Gespeicherte Queue nicht lesbar: ", "Saved queue unreadable: ") + ex.Message);
        }
        _services.Scheduler.Start();
        _services.Log.AddInfo("DackelFXP", Lang.T($"Bereit. Konfiguration: {_services.Paths.Root}", $"Ready. Configuration: {_services.Paths.Root}"));

        _ = Updates.CheckOnStartupAsync();

        // --left / --right <site name>: connect at startup.
        foreach (var (option, pane) in new[] { ("left", Left), ("right", Right) })
        {
            if (Program.Option(option) is not { } name) continue;
            var site = _services.Sites.Sites.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (site is null) _services.Log.AddError("DackelFXP", Lang.T($"Site '{name}' nicht gefunden", $"Site '{name}' not found"));
            else await pane.ConnectAsync(site);
        }
    }

    private async Task<bool> UnlockAsync()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var password = await _services.Dialogs.PromptAsync(Lang.T("Master-Passwort", "Master password"), Lang.T("Master-Passwort für die Site-Liste:", "Master password for the site list:"), password: true);
            if (password is null) return false;
            if (_services.Sites.Unlock(password)) return true;
            await _services.Dialogs.ShowMessageAsync(Lang.T("Master-Passwort", "Master password"), Lang.T("Falsches Passwort.", "Wrong password."));
        }
        return false;
    }

    // ---------------------------------------------------------------- transfers

    private async Task TransferAsync(BrowserPaneViewModel from, IReadOnlyList<FileEntryViewModel> entries, bool startNow)
    {
        var to = from.Other!;
        if (!from.IsRemote && !to.IsRemote)
        {
            await _services.Dialogs.ShowMessageAsync(Lang.T("Übertragen", "Transfer"), Lang.T("Beide Seiten sind lokal. Bitte auf einer Seite mit einer Site verbinden.", "Both panes are local. Please connect one pane to a site."));
            return;
        }
        if (from.CurrentPath.Length == 0 || to.CurrentPath.Length == 0) return;

        var kind = (from.IsRemote, to.IsRemote) switch
        {
            (true, true) => TransferKind.Fxp,
            (true, false) => TransferKind.Download,
            _ => TransferKind.Upload,
        };
        if (kind == TransferKind.Fxp && (!from.Site!.SupportsFxp || !to.Site!.SupportsFxp) && _services.Settings.Current.ShowRelayNotice)
        {
            var (proceed, dontShowAgain) = await _services.Dialogs.ConfirmRelayAsync(from.Site.DisplayName, to.Site!.DisplayName);
            if (!proceed) return;
            if (dontShowAgain)
            {
                _services.Settings.Current.ShowRelayNotice = false;
                try { _services.Settings.Save(); } catch (IOException) { }
            }
        }
        // Names from a server listing are untrusted: refuse any that could escape the target folder.
        var unsafeNames = entries.Where(e => !e.IsDrive && !(to.IsRemote ? EntryName.IsSafeRemote(e.Name) : EntryName.IsSafeLocal(e.Name)))
            .Select(e => e.Name).ToList();
        if (unsafeNames.Count > 0)
        {
            var list = string.Join(", ", unsafeNames.Select(n => "\"" + UnsafeEntryNameException.Printable(n) + "\""));
            _services.Log.AddError("Queue", Lang.T($"Unsichere Dateinamen übersprungen: {list}", $"Unsafe file names skipped: {list}"));
            entries = entries.Where(e => !unsafeNames.Contains(e.Name)).ToList();
        }
        var items = entries.Where(e => !e.IsDrive).Select(e => new QueueItem
        {
            Kind = kind,
            IsDirectory = e.IsDirectory,
            Size = e.IsDirectory ? 0 : e.Entry.Size,
            Modified = e.Entry.Modified,
            Source = Endpoint(from, from.Browser.Combine(from.CurrentPath, e.Name)),
            Target = Endpoint(to, to.Browser.Combine(to.CurrentPath, e.Name)),
        }).ToList();
        _services.Queue.Add(items);
        if (startNow) Queue.Start();
    }

    private async Task DownloadFromListingAsync(BrowserPaneViewModel pane, RemoteBrowser remote, RecursiveListingEntry file,
        bool startNow, Avalonia.Controls.Window owner)
    {
        var title = Lang.T("Rekursive Suche", "Recursive search");
        var name = FtpPath.GetName(file.Path);
        if (file.IsDirectory || !file.HasSafePath || !EntryName.IsSafeLocal(name))
        {
            await _services.Dialogs.ShowMessageAsync(title, new UnsafeEntryNameException(name).Message);
            return;
        }
        if (!StillConnected()) { await ShowStaleAsync(); return; }

        var directory = pane.Other is { IsRemote: false, CurrentPath.Length: > 0 } local ? local.CurrentPath : null;
        if (directory is null)
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
            {
                Title = Lang.T("Downloadziel wählen", "Choose download destination"),
            });
            directory = folders.FirstOrDefault()?.TryGetLocalPath();
        }
        if (directory is null) return;
        if (!StillConnected()) { await ShowStaleAsync(); return; }

        try
        {
            _services.Queue.Add([new QueueItem
            {
                Kind = TransferKind.Download, Size = file.Size, Modified = file.Modified,
                Source = new TransferEndpoint(remote.Site.Id, file.Path, remote.Title),
                Target = new TransferEndpoint(null, Path.Combine(Path.GetFullPath(directory), name)),
            }]);
            if (startNow) Queue.Start();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException)
        {
            await _services.Dialogs.ShowMessageAsync(title, ex.Message);
        }

        bool StillConnected() => ReferenceEquals(pane.Browser, remote) &&
            _services.Sites.Find(remote.Site.Id) is { } site && site.Protocol == remote.Site.Protocol &&
            site.Host.Equals(remote.Site.Host, StringComparison.OrdinalIgnoreCase) && site.Port == remote.Site.Port &&
            site.LoginUser == remote.Site.LoginUser && site.TlsMode == remote.Site.TlsMode;

        Task ShowStaleAsync() => _services.Dialogs.ShowMessageAsync(title,
            Lang.T("Die verbundene Site hat sich geändert. Starte die Suche erneut.", "The pane changed sites. Run the search again."));
    }

    private Task UploadDroppedAsync(BrowserPaneViewModel target, IReadOnlyList<string> paths)
    {
        if (target.Site is null) return Task.CompletedTask;
        var items = paths.Where(p => File.Exists(p) || Directory.Exists(p)).Select(p => new QueueItem
        {
            Kind = TransferKind.Upload,
            IsDirectory = Directory.Exists(p),
            Size = File.Exists(p) ? new FileInfo(p).Length : 0,
            Source = new TransferEndpoint(null, p),
            Target = Endpoint(target, target.Browser.Combine(target.CurrentPath, Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar)))),
        }).ToList();
        _services.Queue.Add(items);
        Queue.Start();
        return Task.CompletedTask;
    }

    private static TransferEndpoint Endpoint(BrowserPaneViewModel pane, string path) =>
        pane.Site is { } site ? new TransferEndpoint(site.Id, path, site.DisplayName) : new TransferEndpoint(null, path);

    private void OnQueueCompleted()
    {
        _services.Log.AddInfo("Queue", Lang.T("Queue abgearbeitet", "Queue finished"));
        _ = Left.RefreshAsync();
        _ = Right.RefreshAsync();
        if (_services.Settings.Current.OnQueueComplete == CompletionAction.Exit) CloseRequested?.Invoke();
    }

    private void OnSchedule(ScheduleEntry entry)
    {
        _services.Log.AddInfo(Lang.T("Planer", "Scheduler"), Lang.T($"Ausgelöst: {entry.Name} ({entry.Action})", $"Triggered: {entry.Name} ({entry.Action})"));
        if (entry.Action == ScheduleAction.StopQueue)
        {
            _ = _services.Engine.StopAsync();
            return;
        }
        if (!string.IsNullOrWhiteSpace(entry.QueueFile) && File.Exists(entry.QueueFile))
            _services.Queue.Load(entry.QueueFile);
        Queue.Start();
    }

    // ---------------------------------------------------------------- menus

    [RelayCommand]
    private async Task OpenSiteManagerAsync()
    {
        var vm = new SiteManagerViewModel(_services);
        var result = await _services.Dialogs.ShowDialogAsync<SiteManagerResult?>(new SiteManagerWindow { DataContext = vm });
        if (result is { } r) await (r.RightPane ? Right : Left).ConnectAsync(r.Site);
    }

    [RelayCommand]
    private async Task QuickConnectAsync()
    {
        var vm = new QuickConnectViewModel(_services.Settings.Current.QuickConnectHistory);
        var site = await _services.Dialogs.ShowDialogAsync<Site?>(new QuickConnectWindow { DataContext = vm });
        if (site is null) return;
        _services.Sites.AddTemporary(site);
        var history = _services.Settings.Current.QuickConnectHistory;
        history.Remove(vm.HistoryKey);
        history.Insert(0, vm.HistoryKey);
        if (history.Count > 20) history.RemoveRange(20, history.Count - 20);
        _services.Settings.Save();
        await ActivePane.ConnectAsync(site);
    }

    [RelayCommand]
    private Task ConnectSiteAsync(Site site) => ActivePane.ConnectAsync(site);

    private void ApplySortSettings()
    {
        FileEntryViewModel.SortLinksOnTop = _services.Settings.Current.SortLinksOnTop;
        Left.Resort();
        Right.Resort();
    }

    [RelayCommand]
    private void FocusCommandLine()
    {
        BottomTabIndex = 1;
        if (ActivePane.IsRemote) CommandBar.Target = ActivePane;
        CommandBar.RequestFocus();
    }

    [RelayCommand]
    private void OpenCommandLibrary() => _services.Dialogs.ShowText(
        Lang.T("FTP-Befehlsbibliothek", "FTP command library"), FtpCommandReference.HelpText());

    [RelayCommand]
    private Task RunSavedMenuCommandAsync(CustomCommand command) =>
        CommandPane is { } pane && SavedMenuCommands.Contains(command)
            ? pane.RunCustomCommandCommand.ExecuteAsync(command) : Task.CompletedTask;

    [RelayCommand]
    private async Task RunBuiltInCommandAsync(FtpCommandInfo entry)
    {
        if (CommandPane is not { } pane || !BuiltInCommands.Contains(entry)) return;
        var browser = pane.Browser;
        var directory = pane.CurrentPath;
        switch (entry.Command)
        {
            case "CWD":
                var path = await _services.Dialogs.PromptAsync("CWD", Lang.T("Ordnerpfad", "Folder path"), directory);
                if (!string.IsNullOrWhiteSpace(path) && ReferenceEquals(browser, pane.Browser))
                    await pane.NavigateAsync(browser.Combine(directory, path.Trim()));
                return;
            case "CDUP":
                await pane.NavigateAsync(browser.GetParent(directory));
                return;
            case "MKD":
                await pane.MakeDirectoryCommand.ExecuteAsync(null);
                return;
            case "RNFR / RNTO":
                await pane.RenameCommand.ExecuteAsync(null);
                return;
            case "SITE CHMOD":
                await pane.ChmodCommand.ExecuteAsync(null);
                return;
            case "DELE" or "RMD":
                var selected = pane.Selection.Count == 1 ? pane.Selection[0] : null;
                if (selected is null || selected.IsDirectory != (entry.Command == "RMD") || !EntryName.IsSafeRemote(selected.Name))
                {
                    await _services.Dialogs.ShowMessageAsync(entry.Command, entry.Command == "RMD"
                        ? Lang.T("Wähle einen leeren Ordner.", "Select one empty folder.")
                        : Lang.T("Wähle eine Datei.", "Select one file."));
                    return;
                }
                var target = browser.Combine(directory, selected.Name);
                if (await _services.Dialogs.ConfirmAsync(entry.Command,
                        Lang.T($"'{target}' auf {pane.Title} löschen?", $"Delete '{target}' on {pane.Title}?")) &&
                    ReferenceEquals(browser, pane.Browser))
                {
                    await pane.SendCommandsAsync([$"{entry.Command} {target}"]);
                    if (ReferenceEquals(browser, pane.Browser) && pane.CurrentPath == directory) await pane.RefreshAsync();
                }
                return;
        }

        var template = entry.Command == "SITE" ? "SITE %1" : entry.Template;
        await pane.RunCustomCommandCommand.ExecuteAsync(new CustomCommand
        {
            Name = entry.Command, Commands = template,
            AskForParameter = template.Contains("%1", StringComparison.Ordinal),
        });
    }

    [RelayCommand]
    private void SetLanguage(string code)
    {
        _services.Settings.Current.Language = code;
        _services.Settings.Save();
        Lang.Code = code;
    }

    private void OnLanguageChanged()
    {
        App.ApplyLanguage();
        OnPropertyChanged(nameof(IsGerman));
        Left.RefreshTexts();
        Right.RefreshTexts();
        Queue.RefreshTexts();
        Log.RefreshTexts();
        Statistics.RefreshTexts();
        Updates.RefreshTexts();
        CommandBar.RefreshCommandHint();
        RefreshCommandMenu();
    }

    [RelayCommand]
    private async Task OpenSettingsAsync()
    {
        var vm = new SettingsViewModel(_services);
        await _services.Dialogs.ShowDialogAsync(new SettingsWindow { DataContext = vm });
        Left.NotifySitesChanged();
        Right.NotifySitesChanged();
        CommandBar.RefreshCustomCommands();
        Queue.RefreshSettings();
        ApplySortSettings();
        Lang.Code = _services.Settings.Current.Language;
    }

    private StatisticsWindow? _statisticsWindow;

    /// <summary>Opens the statistics window (non-modal, only once; a second click brings it to the front).</summary>
    [RelayCommand]
    private void OpenStatistics()
    {
        if (_statisticsWindow is { } open)
        {
            open.Activate();
            return;
        }
        _ = Statistics.RefreshAsync();
        var window = new StatisticsWindow { DataContext = Statistics };
        window.Closed += (_, _) => _statisticsWindow = null;
        _statisticsWindow = window;
        if (_services.Dialogs.Owner is { } owner) window.Show(owner);
        else window.Show();
    }

    [RelayCommand]
    private void CompareFolders()
    {
        static IEnumerable<CompareEntry> ToCompare(BrowserPaneViewModel p) =>
            p.AllEntries.Select(e => new CompareEntry(e.Name, e.IsDirectory, e.Entry.Size, e.Entry.Modified));
        var (left, right) = DirectoryComparer.Compare(ToCompare(Left), ToCompare(Right));
        foreach (var e in Left.AllEntries) e.Compare = left.TryGetValue(e.Name, out var s) ? s : null;
        foreach (var e in Right.AllEntries) e.Compare = right.TryGetValue(e.Name, out var s) ? s : null;
        var diff = left.Values.Count(v => v != CompareStatus.Same) + right.Values.Count(v => v == CompareStatus.OnlyRight);
        _services.Log.AddInfo(Lang.T("Vergleich", "Compare"), Lang.T($"{Left.CurrentPath} ↔ {Right.CurrentPath}: {diff} Unterschiede", $"{Left.CurrentPath} ↔ {Right.CurrentPath}: {diff} differences"));
    }

    [RelayCommand]
    private void ClearCompare()
    {
        foreach (var e in Left.AllEntries.Concat(Right.AllEntries)) e.Compare = null;
    }

    [RelayCommand]
    private Task TransferDifferencesAsync()
    {
        CompareFolders();
        var pane = ActivePane;
        return pane.TransferAsync(pane.DifferentEntries(), startNow: false);
    }

    [RelayCommand]
    private async Task SetMasterPasswordAsync()
    {
        var password = await _services.Dialogs.PromptAsync(Lang.T("Master-Passwort", "Master password"),
            Lang.T("Neues Master-Passwort (leer lassen zum Entfernen).\nOhne Master-Passwort wird ein lokaler Schlüssel verwendet.",
                "New master password (leave empty to remove).\nWithout a master password a local key file is used."), password: true);
        if (password is null) return;
        if (password.Length > 0)
        {
            var repeat = await _services.Dialogs.PromptAsync(Lang.T("Master-Passwort", "Master password"), Lang.T("Passwort wiederholen:", "Repeat password:"), password: true);
            if (repeat != password)
            {
                await _services.Dialogs.ShowMessageAsync(Lang.T("Master-Passwort", "Master password"), Lang.T("Die Passwörter stimmen nicht überein.", "The passwords do not match."));
                return;
            }
        }
        _services.Sites.SetMasterPassword(password.Length == 0 ? null : password);
        await _services.Dialogs.ShowMessageAsync(Lang.T("Master-Passwort", "Master password"), password.Length == 0 ? Lang.T("Master-Passwort entfernt.", "Master password removed.") : Lang.T("Master-Passwort gesetzt.", "Master password set."));
    }

    [RelayCommand]
    private async Task DisconnectAllAsync()
    {
        await _services.Connections.DisconnectAllAsync();
        _services.Log.AddInfo("DackelFXP", Lang.T("Alle Verbindungen getrennt", "All connections closed"));
    }

    [RelayCommand]
    private Task AboutAsync() => _services.Dialogs.ShowMessageAsync(Lang.T("Über DackelFXP", "About DackelFXP"),
        $"DackelFXP {typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3)} – FTP/FTPS/FXP-Client\n.NET {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}\n\n" +
        Lang.T("Unterstützt: FTP, FTPS (explizit/implizit), Secure FXP (SSCN/CPSV), PRET, MLSD/STAT -l, Queue, Skiplisten, Planer.", "Supports: FTP, FTPS (explicit/implicit), secure FXP (SSCN/CPSV), PRET, MLSD/STAT -l, queue, skiplists, scheduler."));

    [RelayCommand]
    private void Exit() => CloseRequested?.Invoke();

}
