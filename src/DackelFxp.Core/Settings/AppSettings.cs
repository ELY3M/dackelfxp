using DackelFxp.Core.Infrastructure;
using DackelFxp.Core.Rules;

namespace DackelFxp.Core.Settings;

public enum ScheduleAction { StartQueue, StopQueue }

public enum CompletionAction { None, DisconnectAll, Exit }

public sealed class ScheduleEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "";
    public ScheduleAction Action { get; set; } = ScheduleAction.StartQueue;
    /// <summary>Time of day (local).</summary>
    public TimeOnly Time { get; set; } = new(3, 0);
    /// <summary>Empty = only once on <see cref="Date"/>.</summary>
    public List<DayOfWeek> Days { get; set; } = [];
    public DateOnly? Date { get; set; }
    /// <summary>Optional queue file to load before starting.</summary>
    public string? QueueFile { get; set; }
    public DateTimeOffset? LastRun { get; set; }
}

/// <summary>A user-defined command sequence. Placeholders: %f file, %d directory, %p full path, %s site name.</summary>
public sealed class CustomCommand : ObservableModel
{
    public string Name { get; set => Set(ref field, value); } = "";
    /// <summary>One raw command per line, e.g. "SITE NUKE %p 3 bad".</summary>
    public string Commands { get; set => Set(ref field, value); } = "";
    /// <summary>Null = all sites.</summary>
    public Guid? SiteId { get; set; }
    public bool AskForParameter { get; set => Set(ref field, value); }

    /// <summary>True if a line deletes or renames the selected entry (%p or %f).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ChangesSelectedEntry => Commands.Split('\n').Any(line =>
        DackelFxp.Ftp.FtpClient.CommandVerb(line.TrimEnd()) is "DELE" or "RMD" or "XRMD" or "RNFR" &&
        (line.Contains("%p", StringComparison.Ordinal) || line.Contains("%f", StringComparison.Ordinal)));

    public IEnumerable<string> Expand(string? directory, string? file, string siteName, string? parameter = null)
    {
        var path = directory is null ? file : (file is null ? directory : DackelFxp.Ftp.Protocol.FtpPath.Combine(directory, file));
        foreach (var line in Commands.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return line
                .Replace("%f", file ?? "")
                .Replace("%d", directory ?? "")
                .Replace("%p", path ?? "")
                .Replace("%s", siteName)
                .Replace("%1", parameter ?? "");
        }
    }
}

/// <summary>One column of a file list; the order of the list is the display order.</summary>
public sealed class ListColumn
{
    public string Key { get; set; } = "";
    public bool Visible { get; set; } = true;
    /// <summary>Pixel width; 0 = default width.</summary>
    public double Width { get; set; }
}

public sealed class AppSettings
{
    public int TransferSlots { get; set; } = 2;
    /// <summary>KB/s, 0 = unlimited.</summary>
    public int GlobalSpeedLimitKb { get; set; }
    /// <summary>Active mode (PORT/EPRT): address announced to servers outside the local network. Empty = local address.</summary>
    public string ActiveExternalIp { get; set; } = "";
    /// <summary>Active mode: local port range, e.g. as forwarded in the router. 0 = any free port.</summary>
    public int ActivePortMin { get; set; }
    public int ActivePortMax { get; set; }
    public FileExistsPolicy FileExists { get; set; } = new();
    public bool TransferFilesBeforeFolders { get; set; } = true;
    public bool PreserveTimestamps { get; set; } = true;
    public bool VerifySfvAfterDownload { get; set; }
    public int IdleDisconnectMinutes { get; set; } = 10;
    public CompletionAction OnQueueComplete { get; set; } = CompletionAction.None;
    /// <summary>Remove successfully finished items from the queue automatically.</summary>
    public bool RemoveFinishedItems { get; set; }
    /// <summary>Explain once that site-to-site transfers with SFTP run through this client.</summary>
    public bool ShowRelayNotice { get; set; } = true;

    public string DefaultSkipList { get; set; } = "Standard";
    public List<SkipList> SkipLists { get; set; } = [SkipList.CreateDefault()];
    public List<CustomCommand> CustomCommands { get; set; } =
    [
        new() { Name = "Site Help", Commands = "SITE HELP" },
        new() { Name = "Who", Commands = "SITE WHO" },
    ];
    public List<ScheduleEntry> Schedules { get; set; } = [];

    public bool IdentEnabled { get; set; }
    public int IdentPort { get; set; } = 113;
    public string IdentUser { get; set; } = "dackel";

    public string Theme { get; set; } = "Dark";
    /// <summary>Font for the whole UI.</summary>
    public string FontFamily { get; set; } = "Consolas";
    /// <summary>Font size of file lists, queue and log.</summary>
    public double ListFontSize { get; set; } = 12;
    /// <summary>Show symbolic links above folders and files.</summary>
    public bool SortLinksOnTop { get; set; }
    /// <summary>Column order, visibility and width of the left / right file list; empty = default.</summary>
    public List<ListColumn> LeftColumns { get; set; } = [];
    public List<ListColumn> RightColumns { get; set; } = [];
    /// <summary>"de" or "en"; empty = German.</summary>
    public string Language { get; set; } = "";
    /// <summary>Look for a new version on startup, at most once a day.</summary>
    public bool CheckForUpdates { get; set; } = true;
    public DateTimeOffset? LastUpdateCheck { get; set; }
    /// <summary>Version the user does not want to be reminded of, e.g. "1.4.0".</summary>
    public string SkippedUpdate { get; set; } = "";
    public string LastLocalPath { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public double WindowWidth { get; set; } = 1400;
    public double WindowHeight { get; set; } = 900;
    public bool WindowMaximized { get; set; }
    public List<string> QuickConnectHistory { get; set; } = [];

    public SkipList? FindSkipList(string? name) =>
        SkipLists.FirstOrDefault(s => s.Name == (name ?? DefaultSkipList)) ?? SkipLists.FirstOrDefault();
}

public sealed class SettingsStore(AppPaths paths)
{
    public AppSettings Current { get; private set; } = new();

    public event Action? Changed;

    public void Load() => Current = Json.Load<AppSettings>(paths.SettingsFile) ?? new AppSettings();

    public void Save()
    {
        Json.Save(paths.SettingsFile, Current);
        Changed?.Invoke();
    }
}
