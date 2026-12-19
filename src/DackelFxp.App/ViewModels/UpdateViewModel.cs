using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DackelFxp.App.Services;
using DackelFxp.Core.Updates;
using DackelFxp.Ftp;

namespace DackelFxp.App.ViewModels;

/// <summary>Looks for new versions, shows the notice in the status bar and runs the update.</summary>
public sealed partial class UpdateViewModel(AppServices services) : ObservableObject
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);
    private int _percent;

    public static Version CurrentVersion { get; } =
        UpdateService.Normalize(typeof(UpdateViewModel).Assembly.GetName().Version ?? new Version(0, 0, 0));

    private static string Title => Lang.T("Update", "Update");

    /// <summary>Closes the program so that the downloaded update gets installed.</summary>
    public Action? RestartRequested { get; init; }
    /// <summary>Program file that is replaced; null if it cannot update itself (replaced in tests).</summary>
    internal string? ProgramFile { get; set; } = UpdateInstaller.IsSupported(Environment.ProcessPath) ? Environment.ProcessPath : null;
    /// <summary>Opens a web page (replaced in tests).</summary>
    internal Action<string> OpenPage { get; set; } = OpenInBrowser;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Notice), nameof(HasNotice))]
    public partial UpdateInfo? Available { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Notice))]
    public partial bool IsDownloading { get; private set; }

    public bool HasNotice => Available is not null;
    public string Notice => Available is not { } update ? ""
        : IsDownloading ? Lang.T($"Update wird geladen… {_percent} %", $"Downloading update… {_percent} %")
        : services.PendingUpdate is not null ? Lang.T($"Update {update.Version} wird beim Beenden installiert", $"Update {update.Version} is installed on exit")
        : Lang.T($"Update {update.Version} verfügbar", $"Update {update.Version} available");

    public void RefreshTexts() => OnPropertyChanged(nameof(Notice));

    /// <summary>Quiet check: a new version only shows the notice, errors only go to the log.</summary>
    public async Task CheckOnStartupAsync()
    {
        if (ProgramFile is { } program) _ = UpdateInstaller.CleanUpAsync(program);
        if (Program.Option(PendingUpdate.FailedOption) is { } failure)
            services.Log.AddError(Title, Lang.T($"Das Update konnte nicht installiert werden: {failure}", $"The update could not be installed: {failure}"));

        var settings = services.Settings.Current;
        if (!settings.CheckForUpdates) return;
        // A date in the future (clock was wrong) must not switch the check off.
        if (settings.LastUpdateCheck is { } last && DateTimeOffset.Now - last is var age && age >= TimeSpan.Zero && age < CheckInterval) return;
        try
        {
            var update = await FindAsync();
            if (update is not null && update.Version.ToString() != services.Settings.Current.SkippedUpdate) Available = update;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            services.Log.AddInfo(Title, Lang.T($"Suche nach Updates nicht möglich: {ex.Message}", $"Could not check for updates: {ex.Message}"));
        }
    }

    /// <summary>Check from the menu: always answers with a dialog and also offers a skipped version.</summary>
    [RelayCommand]
    private async Task CheckAsync()
    {
        if (!IsDownloading && services.PendingUpdate is null)
        {
            try { Available = await FindAsync(); }
            catch (Exception ex) when (IsExpected(ex))
            {
                await services.Dialogs.ShowMessageAsync(Title, Lang.T($"Suche nach Updates nicht möglich:\n{ex.Message}", $"Could not check for updates:\n{ex.Message}"));
                return;
            }
            if (Available is null)
            {
                await services.Dialogs.ShowMessageAsync(Title, Lang.T($"DackelFXP {CurrentVersion} ist aktuell.", $"DackelFXP {CurrentVersion} is up to date."));
                return;
            }
        }
        await ShowAsync();
    }

    private async Task<UpdateInfo?> FindAsync()
    {
        var update = await services.Updates.CheckAsync(CurrentVersion);
        services.Settings.Current.LastUpdateCheck = DateTimeOffset.Now; // saved on exit
        return update;
    }

    /// <summary>Asks what to do with the available version.</summary>
    [RelayCommand]
    private async Task ShowAsync()
    {
        if (IsDownloading || Available is not { } update) return;
        if (services.PendingUpdate is not null)
        {
            await OfferRestartAsync(update);
            return;
        }
        var canInstall = ProgramFile is not null && update.Package is not null;
        switch (await services.Dialogs.AskUpdateAsync(update, CurrentVersion, canInstall))
        {
            case UpdateChoice.Skip:
                services.Settings.Current.SkippedUpdate = update.Version.ToString();
                try { services.Settings.Save(); } catch (IOException) { }
                Available = null;
                break;
            case UpdateChoice.Update when canInstall:
                await InstallAsync(update, update.Package!, ProgramFile!);
                break;
            case UpdateChoice.Update:
                OpenPage(update.PageUrl);
                break;
        }
    }

    private async Task InstallAsync(UpdateInfo update, UpdatePackage package, string program)
    {
        _percent = 0;
        IsDownloading = true;
        try
        {
            var progress = new Progress<long>(bytes =>
            {
                var percent = (int)(bytes * 100 / package.Size);
                if (percent == _percent) return;
                _percent = percent;
                OnPropertyChanged(nameof(Notice));
            });
            await services.Updates.DownloadAsync(package, UpdateInstaller.StagedFile(program), progress);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            IsDownloading = false;
            if (await services.Dialogs.ConfirmAsync(Title,
                    Lang.T($"Das Update konnte nicht geladen werden:\n{ex.Message}\n\nStattdessen die Download-Seite öffnen?",
                        $"The update could not be downloaded:\n{ex.Message}\n\nOpen the download page instead?")))
                OpenPage(update.PageUrl);
            return;
        }
        services.PendingUpdate = new PendingUpdate(program, restart: false);
        IsDownloading = false;
        await OfferRestartAsync(update);
    }

    /// <summary>The restart never interrupts transfers: while the queue runs, the update waits for the next exit.</summary>
    private async Task OfferRestartAsync(UpdateInfo update)
    {
        if (!services.Engine.IsRunning && !await services.Dialogs.ConfirmAsync(Title,
                Lang.T($"DackelFXP {update.Version} ist bereit. Jetzt neu starten?", $"DackelFXP {update.Version} is ready. Restart now?"),
                Lang.T("Neu starten", "Restart"), Lang.T("Beim Beenden installieren", "Install on exit"))) return;
        // Asked again: the scheduler may have started the queue while the dialog was open.
        if (services.Engine.IsRunning)
        {
            await services.Dialogs.ShowMessageAsync(Title, Lang.T(
                $"Es laufen noch Übertragungen. DackelFXP {update.Version} wird installiert, sobald du das Programm beendest.",
                $"Transfers are still running. DackelFXP {update.Version} is installed when you close the program."));
            return;
        }
        services.PendingUpdate = new PendingUpdate(ProgramFile!, restart: true);
        RestartRequested?.Invoke();
    }

    /// <summary>No network, no write permission, unusable download. OperationCanceledException: HTTP timeout.</summary>
    private static bool IsExpected(Exception ex) =>
        ex is UpdateException or HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException;

    private static void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
    }
}
