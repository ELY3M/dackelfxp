using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DackelFxp.App.Services;
using DackelFxp.Core.Queue;
using DackelFxp.Core.Tests;
using DackelFxp.Core.Updates;

namespace DackelFxp.App.Tests;

public class UpdateUiTests
{
    private static async Task<UiFixture> OpenAsync(FakeReleases releases, Action<AppServices>? configure = null)
    {
        var ui = await UiFixture.CreateAsync(configure: services =>
        {
            services.Updates = new UpdateService(releases);
            services.Settings.Current.CheckForUpdates = true;
            configure?.Invoke(services);
        });
        ui.Services.Dialogs.Owner = ui.Window;
        Dispatcher.UIThread.RunJobs();
        return ui;
    }

    private static Button Notice(UiFixture ui) => ui.Window.FindControl<Button>("UpdateNotice")!;

    /// <summary>Waits for a dialog, checks its text and presses the button at the given position.</summary>
    private static async Task AnswerAsync(UiFixture ui, string text, int button)
    {
        await UiFixture.WaitUntilAsync(() => ui.Window.OwnedWindows.Count == 1);
        var dialog = ui.Window.OwnedWindows[0];
        Assert.Contains(text, dialog.GetVisualDescendants().OfType<SelectableTextBlock>().First().Text);
        var buttons = ((StackPanel)((StackPanel)dialog.Content!).Children[^1]).Children.OfType<Button>().ToList();
        buttons[button].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UiFixture.WaitUntilAsync(() => !ui.Window.OwnedWindows.Contains(dialog));
    }

    [AvaloniaFact]
    public async Task Startup_Check_Shows_A_Notice_And_Skip_Hides_It_For_Good()
    {
        await using var ui = await OpenAsync(new FakeReleases());
        await UiFixture.WaitUntilAsync(() => Notice(ui).IsVisible);
        Assert.Contains("99.1.0", (string)Notice(ui).Content!);
        Assert.Empty(ui.Window.OwnedWindows);
        Assert.NotNull(ui.Services.Settings.Current.LastUpdateCheck);

        var show = ui.Vm.Updates.ShowCommand.ExecuteAsync(null);
        await AnswerAsync(ui, "99.1.0", button: 1);
        await show;
        Assert.False(Notice(ui).IsVisible);
        Assert.Equal("99.1.0", ui.Services.Settings.Current.SkippedUpdate);

        ui.Services.Settings.Current.LastUpdateCheck = null;
        await ui.Vm.Updates.CheckOnStartupAsync();
        Assert.False(ui.Vm.Updates.HasNotice);

        // The menu still offers the skipped version.
        var check = ui.Vm.Updates.CheckCommand.ExecuteAsync(null);
        await AnswerAsync(ui, "99.1.0", button: 2);
        await check;
        Assert.True(ui.Vm.Updates.HasNotice);
    }

    [AvaloniaFact]
    public async Task Startup_Check_Runs_Once_A_Day_And_Can_Be_Switched_Off()
    {
        var releases = new FakeReleases();
        await using var ui = await OpenAsync(releases, s => s.Settings.Current.LastUpdateCheck = DateTimeOffset.Now.AddHours(-23));
        Assert.Equal(0, releases.Requests);

        ui.Services.Settings.Current.LastUpdateCheck = DateTimeOffset.Now.AddHours(-25);
        ui.Services.Settings.Current.CheckForUpdates = false;
        await ui.Vm.Updates.CheckOnStartupAsync();
        Assert.Equal(0, releases.Requests);

        ui.Services.Settings.Current.CheckForUpdates = true;
        await ui.Vm.Updates.CheckOnStartupAsync();
        Assert.Equal(1, releases.Requests);

        ui.Services.Settings.Current.LastUpdateCheck = DateTimeOffset.Now.AddYears(1);
        await ui.Vm.Updates.CheckOnStartupAsync();
        Assert.Equal(2, releases.Requests);
    }

    [AvaloniaFact]
    public async Task Startup_Errors_Are_Silent_But_The_Menu_Reports_Them()
    {
        await using var ui = await OpenAsync(new FakeReleases { Status = System.Net.HttpStatusCode.Forbidden });
        Assert.Empty(ui.Window.OwnedWindows);
        Assert.False(ui.Vm.Updates.HasNotice);
        Assert.Null(ui.Services.Settings.Current.LastUpdateCheck);

        var check = ui.Vm.Updates.CheckCommand.ExecuteAsync(null);
        await AnswerAsync(ui, "403", button: 0);
        await check;
    }

    [AvaloniaFact]
    public async Task Without_In_Place_Update_The_Download_Page_Opens()
    {
        await using var ui = await OpenAsync(new FakeReleases());
        string? opened = null;
        ui.Vm.Updates.OpenPage = url => opened = url;
        ui.Vm.Updates.ProgramFile = null;
        var check = ui.Vm.Updates.CheckCommand.ExecuteAsync(null);
        await AnswerAsync(ui, "99.1.0", button: 0);
        await check;
        Assert.Equal("https://github.com/keksi2k/dackelfxp/releases/tag/v99.1.0", opened);
    }

    [AvaloniaFact]
    public async Task Update_Waits_For_Running_Transfers_And_Is_Installed_On_Exit()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "In-place update is Windows only");
        await using var ui = await OpenAsync(new FakeReleases());
        var program = Path.Combine(ui.Root, "DackelFxp.exe");
        File.WriteAllText(program, "old program");
        ui.Vm.Updates.ProgramFile = program;
        var closeRequested = false;
        ui.Vm.CloseRequested += () => closeRequested = true;

        // A slow download keeps the queue running.
        ui.Server.Files["/incoming/slow.bin"] = new byte[10];
        ui.Server.RetrDelay = TimeSpan.FromSeconds(30);
        ui.Services.Queue.Add([new QueueItem
        {
            Kind = TransferKind.Download, Size = 10,
            Source = new TransferEndpoint(ui.Vm.Left.Site!.Id, "/incoming/slow.bin", "Fake"),
            Target = new TransferEndpoint(null, Path.Combine(ui.LocalDir, "slow.bin")),
        }]);
        ui.Services.Engine.Start();
        Assert.True(ui.Services.Engine.IsRunning);

        var check = ui.Vm.Updates.CheckCommand.ExecuteAsync(null);
        await AnswerAsync(ui, "99.1.0", button: 0);
        await AnswerAsync(ui, "99.1.0", button: 0);
        await check;
        Assert.False(closeRequested);
        Assert.Equal("old program", File.ReadAllText(program));

        ui.Services.PendingUpdate!.Install();
        Assert.Equal("new program", File.ReadAllText(program));
    }

    /// <summary>
    /// The restart is requested while a dialog is still closing. Closing the main window right then left the
    /// process running without a window on Windows (not reproducible headless), so it has to happen afterwards.
    /// </summary>
    [AvaloniaFact]
    public async Task Restart_Does_Not_Close_The_Main_Window_Synchronously()
    {
        await using var ui = await UiFixture.CreateAsync();
        var closeRequested = false;
        ui.Vm.CloseRequested += () => closeRequested = true;
        ui.Vm.Updates.RestartRequested!.Invoke();
        Assert.False(closeRequested);
        await UiFixture.WaitUntilAsync(() => closeRequested);
    }

    [AvaloniaFact]
    public async Task A_Bad_Download_Offers_The_Download_Page_And_Installs_Nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "In-place update is Windows only");
        var releases = new FakeReleases();
        releases.Archive[^1] ^= 1;
        await using var ui = await OpenAsync(releases);
        string? opened = null;
        ui.Vm.Updates.OpenPage = url => opened = url;
        ui.Vm.Updates.ProgramFile = Path.Combine(ui.Root, "DackelFxp.exe");
        var check = ui.Vm.Updates.CheckCommand.ExecuteAsync(null);
        await AnswerAsync(ui, "99.1.0", button: 0);
        await AnswerAsync(ui, "Prüfsumme", button: 0);
        await check;
        Assert.Null(ui.Services.PendingUpdate);
        Assert.EndsWith("/tag/v99.1.0", opened);
    }
}
