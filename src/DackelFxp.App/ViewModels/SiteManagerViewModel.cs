using System.Collections.ObjectModel;
using System.Xml;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DackelFxp.App.Services;
using DackelFxp.App.Views.Dialogs;
using DackelFxp.Core.Sites;
using DackelFxp.Ftp;
using DackelFxp.Ftp.Protocol;
using DackelFxp.Ftp.Transfer;

namespace DackelFxp.App.ViewModels;

public sealed record SiteManagerResult(Site Site, bool RightPane);

public sealed partial class SiteTreeNode : ObservableObject
{
    public required string Name { get; init; }
    public string GroupPath { get; init; } = "";
    public Site? Site { get; init; }
    public bool IsGroup => Site is null;
    public ObservableCollection<SiteTreeNode> Children { get; } = [];
    [ObservableProperty] public partial bool IsExpanded { get; set; } = true;
    public string Icon => IsGroup ? "FolderIcon" : "DriveIcon";
}

public sealed partial class SiteManagerViewModel : ObservableObject
{
    public string FlashFxpImportLabel => Lang.T("FlashFXP-Import…", "Import FlashFXP…");

    [RelayCommand]
    private async Task ImportFlashFxpAsync(Window? owner)
    {
        if (owner is null) return;
        var title = Lang.T("Aus FlashFXP importieren", "Import from FlashFXP");
        try
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                FileTypeFilter = [new FilePickerFileType("FlashFXP") { Patterns = ["*.ftp", "*.dat"] }],
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
            var preview = await Task.Run(() => FlashFxpImport.Read(path));
            if (preview.Sites.Count == 0)
            {
                await _services.Dialogs.ShowMessageAsync(title, Lang.T("Keine importierbaren Sites gefunden.", "No importable sites found."));
                return;
            }
            var selected = await new FlashFxpImportWindow(preview).ShowDialog<FlashFxpSelection?>(owner);
            if (selected is null || selected.Sites.Count == 0) return;
            var (added, skipped) = _services.Sites.ImportFlashFxp(selected.Sites, selected.IncludeLoginCommands);
            if (added > 0)
            {
                var edit = EditSite;
                Rebuild(edit?.Id);
                EditSite = edit;
                OnPropertyChanged(nameof(Bookmarks));
            }
            await _services.Dialogs.ShowMessageAsync(title, Lang.T(
                $"{added} importiert, {skipped} bereits vorhanden, {preview.Invalid} ungültig.",
                $"{added} imported, {skipped} already present, {preview.Invalid} invalid."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or InvalidOperationException or InvalidDataException)
        {
            // Parse errors can include text from the file. Do not display credentials from an invalid export.
            await _services.Dialogs.ShowMessageAsync(title, Lang.T(
                "Import fehlgeschlagen. Wähle einen unverschlüsselten .ftp-Export oder eine unverschlüsselte Sites.dat.",
                "Import failed. Choose an unencrypted .ftp export or an unencrypted Sites.dat file."));
        }
    }

    private readonly AppServices _services;

    public SiteManagerViewModel(AppServices services)
    {
        _services = services;
        Rebuild(null);
    }

    public ObservableCollection<SiteTreeNode> Roots { get; } = [];
    public IReadOnlyList<string> Groups => _services.Sites.Groups.Order().ToList();
    public IReadOnlyList<string> SkipLists => [.. _services.Settings.Current.SkipLists.Select(s => s.Name)];

    public static SiteProtocol[] Protocols { get; } = Enum.GetValues<SiteProtocol>();
    public static FtpTlsMode[] TlsModes { get; } = Enum.GetValues<FtpTlsMode>();
    public static TlsVersion[] TlsVersions { get; } = Enum.GetValues<TlsVersion>();
    public static FtpDataMode[] DataModes { get; } = Enum.GetValues<FtpDataMode>();
    public static FtpListMethod[] ListMethods { get; } = Enum.GetValues<FtpListMethod>();
    public static FtpPretMode[] PretModes { get; } = Enum.GetValues<FtpPretMode>();
    public static FxpSecureMode[] FxpSecureModes { get; } = Enum.GetValues<FxpSecureMode>();
    public static FxpPassiveSide[] FxpPassiveSides { get; } = Enum.GetValues<FxpPassiveSide>();
    /// <summary>Encodings to choose from; others (e.g. from an import) are added when a site that uses them is opened.</summary>
    public ObservableCollection<string> Encodings { get; } = ["auto", "utf-8", "iso-8859-1", "windows-1252", "ibm437"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSite))]
    public partial SiteTreeNode? SelectedNode { get; set; }

    /// <summary>Copy of the selected site being edited; written back on save.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSite))]
    public partial Site? EditSite { get; private set; }

    [ObservableProperty] public partial Bookmark? SelectedBookmark { get; set; }

    public bool HasSite => EditSite is not null;

    /// <summary>Protocol of the edited site; switching also moves the port between the defaults (21/990 and 22).</summary>
    public SiteProtocol Protocol
    {
        get => EditSite?.Protocol ?? SiteProtocol.Ftp;
        set
        {
            if (EditSite is not { } site || site.Protocol == value) return;
            site.Protocol = value;
            if (value == SiteProtocol.Sftp && site.LoginType == SiteLoginType.Anonymous) site.LoginType = SiteLoginType.Password;
            OnPropertyChanged(nameof(LoginTypes));
            NotifyLogin();
            if (value == SiteProtocol.Sftp && site.Port is 21 or 990) site.Port = 22;
            else if (value == SiteProtocol.Ftp && site.Port == 22) site.Port = site.TlsMode == FtpTlsMode.Implicit ? 990 : 21;
            OnPropertyChanged(nameof(Port));
            OnPropertyChanged(nameof(Protocol));
            OnPropertyChanged(nameof(IsSftp));
            OnPropertyChanged(nameof(IsFtp));
        }
    }

    /// <summary>Port of the edited site (its own property, so the field follows protocol switches).</summary>
    public decimal? Port
    {
        get => EditSite?.Port;
        set
        {
            if (EditSite is not { } site || value is not { } port || site.Port == (int)port) return;
            site.Port = (int)port;
            OnPropertyChanged();
        }
    }

    private static readonly SiteLoginType[] FtpLogins = Enum.GetValues<SiteLoginType>();
    private static readonly SiteLoginType[] SftpLogins = [SiteLoginType.Password, SiteLoginType.AskPassword];

    /// <summary>SSH has no anonymous login.</summary>
    public SiteLoginType[] LoginTypes => IsSftp ? SftpLogins : FtpLogins;

    public SiteLoginType LoginType
    {
        get => EditSite?.LoginType ?? SiteLoginType.Password;
        set
        {
            if (EditSite is not { } site || site.LoginType == value) return;
            site.LoginType = value;
            NotifyLogin();
        }
    }

    public bool UsesUser => LoginType != SiteLoginType.Anonymous;
    public bool UsesPassword => LoginType == SiteLoginType.Password;

    private void NotifyLogin()
    {
        OnPropertyChanged(nameof(LoginType));
        OnPropertyChanged(nameof(UsesUser));
        OnPropertyChanged(nameof(UsesPassword));
    }

    public bool DisableFxp
    {
        get => EditSite?.DisableFxp == true;
        set
        {
            if (EditSite is not { } site || site.DisableFxp == value) return;
            site.DisableFxp = value;
            OnPropertyChanged();
        }
    }

    public bool IsSftp => EditSite?.IsSftp == true;
    public bool IsFtp => EditSite is { IsSftp: false };

    partial void OnEditSiteChanging(Site? value)
    {
        // Before the binding looks for the value, otherwise the field stays empty.
        if (value is { Encoding.Length: > 0 } site && !Encodings.Contains(site.Encoding)) Encodings.Add(site.Encoding);
    }

    partial void OnEditSiteChanged(Site? value)
    {
        OnPropertyChanged(nameof(ClientCertificatePath));
        OnPropertyChanged(nameof(ClientCertificatePassphrase));
        StartClientCertificateCheck(TimeSpan.Zero);
        OnPropertyChanged(nameof(LoginTypes));
        NotifyLogin();
        OnPropertyChanged(nameof(DisableFxp));
        OnPropertyChanged(nameof(Port));
        OnPropertyChanged(nameof(Protocol));
        OnPropertyChanged(nameof(IsSftp));
        OnPropertyChanged(nameof(IsFtp));
    }

    [RelayCommand]
    private async Task BrowseKeyAsync()
    {
        if (EditSite is not { } site) return;
        var path = await _services.Dialogs.PickOpenFileAsync(Lang.T("Privaten Schlüssel wählen", "Choose private key"), "*");
        if (path is null || EditSite != site) return;
        site.PrivateKeyPath = path;
        KeyPathChanged?.Invoke(path);
    }

    /// <summary>Client certificate file of the edited site; every change checks the file.</summary>
    public string ClientCertificatePath
    {
        get => EditSite?.ClientCertificatePath ?? "";
        set
        {
            if (EditSite is not { } site || site.ClientCertificatePath == (value ?? "")) return;
            site.ClientCertificatePath = value ?? "";
            OnPropertyChanged();
            StartClientCertificateCheck(CheckDelay);
        }
    }

    public string ClientCertificatePassphrase
    {
        get => EditSite?.ClientCertificatePassphrase ?? "";
        set
        {
            if (EditSite is not { } site || site.ClientCertificatePassphrase == (value ?? "")) return;
            site.ClientCertificatePassphrase = value ?? "";
            OnPropertyChanged();
            StartClientCertificateCheck(CheckDelay);
        }
    }

    /// <summary>False if no certificate is set or its file is not protected: there is nothing to enter then.</summary>
    [ObservableProperty] public partial bool ClientCertificateUsesPassphrase { get; private set; }
    /// <summary>Result of the last check, shown below the passphrase. Empty = no certificate.</summary>
    [ObservableProperty] public partial string ClientCertificateStatus { get; private set; } = "";
    [ObservableProperty] public partial bool ClientCertificateHasProblem { get; private set; }

    /// <summary>Waits for a pause in typing: opening a protected file is deliberately slow.</summary>
    private static readonly TimeSpan CheckDelay = TimeSpan.FromMilliseconds(300);
    private int _checkVersion;
    /// <summary>The running check (for tests).</summary>
    internal Task ClientCertificateCheckTask { get; private set; } = Task.CompletedTask;

    private void StartClientCertificateCheck(TimeSpan delay) => ClientCertificateCheckTask = CheckClientCertificateAsync(delay);

    private async Task CheckClientCertificateAsync(TimeSpan delay)
    {
        var version = ++_checkVersion;
        var site = EditSite;
        if (site is null || site.ClientCertificatePath.Length == 0)
        {
            ClientCertificateUsesPassphrase = false;
            ClientCertificateHasProblem = false;
            ClientCertificateStatus = "";
            return;
        }

        if (delay > TimeSpan.Zero) await Task.Delay(delay);
        if (version != _checkVersion) return;
        var check = await RunCheckAsync(site);
        if (version == _checkVersion) ApplyCheck(site, check);
    }

    private static Task<FtpClientCertificateCheck> RunCheckAsync(Site site)
    {
        var (path, passphrase) = (site.ClientCertificatePath, site.ClientCertificatePassphrase);
        return Task.Run(() => FtpClientCertificateCheck.Run(path, passphrase));
    }

    private void ApplyCheck(Site site, FtpClientCertificateCheck check)
    {
        if (check.NeedsPassphrase == false && site.ClientCertificatePassphrase.Length > 0)
        {
            // Left over from another file; it would only be in the way.
            site.ClientCertificatePassphrase = "";
            OnPropertyChanged(nameof(ClientCertificatePassphrase));
        }
        ClientCertificateUsesPassphrase = check.NeedsPassphrase != false;
        ClientCertificateHasProblem = !check.IsUsable || check.IsExpired || check.IsNotYetValid;
        ClientCertificateStatus = check switch
        {
            { Error: { } error } => error,
            { IsExpired: true } => Lang.T($"Abgelaufen am {check.NotAfter:d}: {check.Subject}", $"Expired on {check.NotAfter:d}: {check.Subject}"),
            { IsNotYetValid: true } => Lang.T($"Erst gültig ab {check.NotBefore:d}: {check.Subject}", $"Not valid before {check.NotBefore:d}: {check.Subject}"),
            _ => Lang.T($"OK, gültig bis {check.NotAfter:d}: {check.Subject}", $"OK, valid until {check.NotAfter:d}: {check.Subject}"),
        };
    }

    [RelayCommand]
    private async Task BrowseClientCertificateAsync()
    {
        if (EditSite is not { } site) return;
        var path = await _services.Dialogs.PickOpenFileAsync(Lang.T("Client-Zertifikat wählen", "Choose client certificate"), "*");
        if (path is null || EditSite != site) return;
        ClientCertificatePath = path;
    }

    /// <summary>The key file was chosen in the file picker (the site itself raises no change events).</summary>
    public event Action<string>? KeyPathChanged;

    /// <summary>Set by the window to close with a result.</summary>
    public Action<SiteManagerResult?>? Close { get; set; }

    partial void OnSelectedNodeChanged(SiteTreeNode? value)
    {
        EditSite = value?.Site?.Clone();
        OnPropertyChanged(nameof(Bookmarks));
    }

    public ObservableCollection<Bookmark> Bookmarks => EditSite is null ? [] : new(EditSite.Bookmarks);

    private void Rebuild(Guid? select)
    {
        Roots.Clear();
        var groupNodes = new Dictionary<string, SiteTreeNode>();

        SiteTreeNode GroupNode(string path)
        {
            if (groupNodes.TryGetValue(path, out var existing)) return existing;
            var slash = path.LastIndexOf('/');
            var node = new SiteTreeNode { Name = slash < 0 ? path : path[(slash + 1)..], GroupPath = path };
            groupNodes[path] = node;
            if (slash < 0) Roots.Add(node);
            else GroupNode(path[..slash]).Children.Add(node);
            return node;
        }

        foreach (var group in _services.Sites.Groups.Order()) GroupNode(group);
        SiteTreeNode? selected = null;
        foreach (var site in _services.Sites.Sites.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            var node = new SiteTreeNode { Name = site.DisplayName, GroupPath = site.Group, Site = site };
            if (site.Group.Length == 0) Roots.Add(node);
            else GroupNode(site.Group).Children.Add(node);
            if (site.Id == select) selected = node;
        }
        OnPropertyChanged(nameof(Groups));
        SelectedNode = selected;
    }

    [RelayCommand]
    private void NewSite()
    {
        var site = new Site { Group = SelectedNode?.IsGroup == true ? SelectedNode.GroupPath : SelectedNode?.GroupPath ?? "" };
        _services.Sites.AddOrUpdate(site);
        Rebuild(site.Id);
    }

    [RelayCommand]
    private async Task NewGroupAsync()
    {
        var parent = SelectedNode?.GroupPath ?? "";
        var name = await _services.Dialogs.PromptAsync(Lang.T("Neue Gruppe", "New group"), parent.Length > 0 ? Lang.T($"Name der Untergruppe von '{parent}':", $"Name of the subgroup of '{parent}':") : Lang.T("Name der Gruppe:", "Group name:"));
        if (string.IsNullOrWhiteSpace(name)) return;
        _services.Sites.AddGroup(parent.Length > 0 ? $"{parent}/{name.Trim()}" : name.Trim());
        Rebuild(EditSite?.Id);
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (SelectedNode is not { } node) return;
        if (node.Site is { } site)
        {
            if (!await _services.Dialogs.ConfirmAsync(Lang.T("Site löschen", "Delete site"), Lang.T($"'{site.DisplayName}' löschen?", $"Delete '{site.DisplayName}'?"))) return;
            _services.Sites.Remove(site.Id);
        }
        else
        {
            if (!await _services.Dialogs.ConfirmAsync(Lang.T("Gruppe löschen", "Delete group"), Lang.T($"Gruppe '{node.GroupPath}' löschen? Enthaltene Sites wandern in die oberste Ebene.", $"Delete group '{node.GroupPath}'? Its sites move to the top level."))) return;
            _services.Sites.RemoveGroup(node.GroupPath);
        }
        Rebuild(null);
    }

    [RelayCommand]
    private void Duplicate()
    {
        if (EditSite is null) return;
        var copy = EditSite.Clone();
        copy.Id = Guid.NewGuid();
        copy.Name += Lang.T(" (Kopie)", " (copy)");
        copy.TrustedCertificate = null;
        copy.TrustedHostKey = null;
        _services.Sites.AddOrUpdate(copy);
        Rebuild(copy.Id);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (EditSite is not { } site) return;
        if (!site.IsSftp && site.ClientCertificatePath.Length > 0)
        {
            // Check again: the last one may still be running or be outdated.
            _checkVersion++;
            var check = await RunCheckAsync(site);
            if (EditSite != site) return;
            ApplyCheck(site, check);
            // Only ask, do not refuse: the file may just be on a drive that is not connected right now.
            if (!check.IsUsable && !await _services.Dialogs.ConfirmAsync(Lang.T("Client-Zertifikat", "Client certificate"),
                    check.Error + "\n\n" + Lang.T("Site trotzdem speichern?", "Save the site anyway?"))) return;
            if (EditSite != site) return;
        }
        _services.Sites.AddOrUpdate(site);
        Rebuild(site.Id);
    }

    [RelayCommand]
    private void RemoveBookmark()
    {
        if (EditSite is null || SelectedBookmark is null) return;
        EditSite.Bookmarks.Remove(SelectedBookmark);
        OnPropertyChanged(nameof(Bookmarks));
    }

    [RelayCommand]
    private void ConnectLeft() => ConnectSide(false);

    [RelayCommand]
    private void ConnectRight() => ConnectSide(true);

    private void ConnectSide(bool right)
    {
        if (EditSite is null) return;
        _services.Sites.AddOrUpdate(EditSite);
        Close?.Invoke(new SiteManagerResult(_services.Sites.Find(EditSite.Id)!, right));
    }

    [RelayCommand]
    private void Cancel() => Close?.Invoke(null);
}

public sealed partial class QuickConnectViewModel : ObservableObject
{
    public QuickConnectViewModel(IReadOnlyList<string> history)
    {
        History = history;
    }

    public IReadOnlyList<string> History { get; }
    public static SiteProtocol[] Protocols { get; } = Enum.GetValues<SiteProtocol>();
    public static FtpTlsMode[] TlsModes { get; } = Enum.GetValues<FtpTlsMode>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFtp))]
    public partial SiteProtocol Protocol { get; set; } = SiteProtocol.Ftp;
    public bool IsFtp => Protocol == SiteProtocol.Ftp;

    [ObservableProperty] public partial string Host { get; set; } = "";
    [ObservableProperty] public partial int Port { get; set; } = 21;
    [ObservableProperty] public partial string User { get; set; } = "";
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial FtpTlsMode TlsMode { get; set; } = FtpTlsMode.Explicit;
    [ObservableProperty] public partial string? SelectedHistory { get; set; }

    public Action<Site?>? Close { get; set; }

    /// <summary>History entry without password: "tls|user@host:port", for SFTP "Sftp|user@host:port".</summary>
    public string HistoryKey => $"{(Protocol == SiteProtocol.Sftp ? "Sftp" : TlsMode.ToString())}|{User}@{Host}:{Port}";

    partial void OnSelectedHistoryChanged(string? value)
    {
        if (value is null) return;
        var bar = value.IndexOf('|');
        var at = value.LastIndexOf('@');
        var colon = value.LastIndexOf(':');
        if (bar < 0 || at < 0 || colon < at) return;
        if (value[..bar] == "Sftp") Protocol = SiteProtocol.Sftp;
        else if (Enum.TryParse<FtpTlsMode>(value[..bar], out var tls))
        {
            Protocol = SiteProtocol.Ftp;
            TlsMode = tls;
        }
        User = value[(bar + 1)..at];
        Host = value[(at + 1)..colon];
        if (int.TryParse(value[(colon + 1)..], out var port)) Port = port;
    }

    partial void OnProtocolChanged(SiteProtocol value)
    {
        if (value == SiteProtocol.Sftp)
        {
            if (Port is 21 or 990) Port = 22;
        }
        else if (Port == 22) Port = TlsMode == FtpTlsMode.Implicit ? 990 : 21;
    }

    partial void OnTlsModeChanged(FtpTlsMode value)
    {
        if (value == FtpTlsMode.Implicit && Port == 21) Port = 990;
        else if (value != FtpTlsMode.Implicit && Port == 990) Port = 21;
    }

    [RelayCommand]
    private void Connect()
    {
        if (string.IsNullOrWhiteSpace(Host)) return;
        Close?.Invoke(new Site
        {
            Name = $"{Host}:{Port}",
            Host = Host.Trim(),
            Port = Port,
            User = User,
            Password = Password,
            Protocol = Protocol,
            TlsMode = TlsMode,
        });
    }

    [RelayCommand]
    private void Cancel() => Close?.Invoke(null);
}
