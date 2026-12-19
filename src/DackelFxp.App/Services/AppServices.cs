using DackelFxp.Core.Connections;
using DackelFxp.Core.Infrastructure;
using DackelFxp.Core.Queue;
using DackelFxp.Core.Settings;
using DackelFxp.Core.Sites;
using DackelFxp.Core.Stats;
using DackelFxp.Core.Tools;
using DackelFxp.Core.Updates;
using DackelFxp.Ftp;

namespace DackelFxp.App.Services;

/// <summary>Composition root: creates and owns all long-lived services.</summary>
public sealed class AppServices
{
    public AppServices()
    {
        // --config <dir> or DACKELFXP_CONFIG: own config directory (portable mode, tests).
        Paths = new AppPaths(Program.Option("config") ?? Environment.GetEnvironmentVariable("DACKELFXP_CONFIG"));
        Settings = new SettingsStore(Paths);
        Settings.Load();
        if (Settings.Current.Language.Length == 0)
            Settings.Current.Language = "de";
        Lang.Code = Settings.Current.Language;
        Sites = new SiteStore(Paths);
        Sites.Load();
        Dialogs = new DialogService();
        Connections = new ConnectionManager(Sites, Settings, new UiCertificatePrompt(Dialogs)) { PasswordPrompt = new UiPasswordPrompt(Dialogs) };
        Queue = new TransferQueue();
        Engine = new TransferEngine(Queue, Connections, Sites, Settings) { ExistsPrompt = new UiExistsPrompt(Dialogs) };
        Scheduler = new Scheduler(Settings);
        Log = new LogStore(Connections);
        Stats = OpenStats();
        if (Stats is { } stats) Engine.Transferred += record => RecordTransfer(stats, record);
        ApplyIdent();
    }

    public AppPaths Paths { get; }
    public SettingsStore Settings { get; }
    public SiteStore Sites { get; }
    public DialogService Dialogs { get; }
    public ConnectionManager Connections { get; }
    public TransferQueue Queue { get; }
    public TransferEngine Engine { get; }
    public Scheduler Scheduler { get; }
    public LogStore Log { get; }
    public UpdateService Updates { get; set; } = new();
    public IdentServer? Ident { get; private set; }
    /// <summary>Transfer statistics; null if the database could not be opened.</summary>
    public StatsStore? Stats { get; }

    private StatsStore? OpenStats()
    {
        try { return new StatsStore(Paths.StatsFile); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            Log.AddError(Lang.T("Statistik", "Statistics"), Lang.T($"Statistik-Datenbank nicht verfügbar: {ex.Message}", $"Statistics database not available: {ex.Message}"));
            return null;
        }
    }

    private void RecordTransfer(StatsStore stats, TransferRecord record)
    {
        try { stats.Add(record); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            Log.AddError(Lang.T("Statistik", "Statistics"), ex.Message);
        }
    }

    /// <summary>Starts/stops the ident responder according to the settings.</summary>
    public void ApplyIdent()
    {
        var s = Settings.Current;
        if (Ident is not null && (!s.IdentEnabled || Ident.Port != s.IdentPort))
        {
            _ = Ident.DisposeAsync().AsTask();
            Ident = null;
        }
        if (s.IdentEnabled && Ident is null)
        {
            try
            {
                Ident = new IdentServer(s.IdentPort, s.IdentUser);
                Ident.Log += text => Log.AddInfo("Ident", text);
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                var hint = OperatingSystem.IsLinux() && s.IdentPort < 1024
                    ? Lang.T(" (Ports unter 1024 brauchen unter Linux Root oder 'setcap cap_net_bind_service')", " (ports below 1024 need root or 'setcap cap_net_bind_service' on Linux)")
                    : "";
                Log.AddInfo("Ident", Lang.T($"Ident-Server konnte nicht starten: {ex.Message}{hint}", $"Ident server could not start: {ex.Message}{hint}"));
            }
        }
        if (Ident is not null) Ident.User = s.IdentUser;
    }

    public void Shutdown()
    {
        try { Queue.Save(Paths.QueueFile); } catch (IOException) { }
        try { Settings.Save(); } catch (IOException) { }
        var tasks = new List<Task> { Engine.StopAsync(), Connections.DisposeAsync().AsTask(), Scheduler.DisposeAsync().AsTask() };
        if (Ident is not null) tasks.Add(Ident.DisposeAsync().AsTask());
        Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(3));
        StatsStore.ReleaseFiles();
        if (PendingLocation is { } pending) ApplyLocationAndRestart(pending.Kind, pending.CustomRoot);
    }

    /// <summary>Set before closing the main window: on exit the configuration moves there and the program restarts.</summary>
    public (ConfigLocationKind Kind, string? CustomRoot)? PendingLocation { get; set; }

    /// <summary>Set once an update is downloaded: it is installed after the main window has closed.</summary>
    public PendingUpdate? PendingUpdate { get; set; }

    private void ApplyLocationAndRestart(ConfigLocationKind kind, string? customRoot)
    {
        try { Paths.SwitchTo(kind, customRoot); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"DackelFXP: configuration could not be moved: {ex.Message}");
        }
        if (Environment.ProcessPath is not { } exe) return;
        try { System.Diagnostics.Process.Start(exe, Program.Args); }
        catch (System.ComponentModel.Win32Exception ex) { Console.Error.WriteLine($"DackelFXP: restart failed: {ex.Message}"); }
    }
}
