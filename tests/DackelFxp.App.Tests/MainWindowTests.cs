using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DackelFxp.App.Services;
using DackelFxp.App.ViewModels;
using DackelFxp.App.Views;
using DackelFxp.Core.Browsing;
using DackelFxp.Core.Queue;
using DackelFxp.Core.Settings;
using DackelFxp.Core.Sites;
using DackelFxp.Ftp;
using DackelFxp.Ftp.Tests;

[assembly: AvaloniaTestApplication(typeof(DackelFxp.App.Tests.TestAppBuilder))]

namespace DackelFxp.App.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>Main window with a fake FTP site on the left and a local temp folder on the right.</summary>
public sealed class UiFixture : IAsyncDisposable
{
    private UiFixture(FakeFtpServer server, string root, AppServices services, MainWindow window, MainWindowViewModel vm)
    {
        Server = server;
        Root = root;
        Services = services;
        Window = window;
        Vm = vm;
    }

    public FakeFtpServer Server { get; }
    public string Root { get; }
    public string LocalDir => Path.Combine(Root, "local");
    public AppServices Services { get; }
    public MainWindow Window { get; }
    public MainWindowViewModel Vm { get; }

    public static async Task<UiFixture> CreateAsync(Action<FakeFtpServer>? setup = null, Action<AppServices>? configure = null)
    {
        var server = new FakeFtpServer();
        server.Directories["/incoming"] = true;
        server.Directories["/incoming/Release-GRP"] = true;
        server.Files["/incoming/Release-GRP/a.rar"] = new byte[2000];
        server.Files["/incoming/b.nfo"] = [1, 2, 3];
        setup?.Invoke(server);

        var root = Directory.CreateTempSubdirectory("dackel-ui").FullName;
        Directory.CreateDirectory(Path.Combine(root, "local"));
        Environment.SetEnvironmentVariable("DACKELFXP_CONFIG", Path.Combine(root, "config"));
        var services = new AppServices();
        App.Services = services;
        App.ApplyLanguage();
        services.Settings.Current.LastLocalPath = Path.Combine(root, "local");
        services.Settings.Current.CheckForUpdates = false; // no network access in tests
        configure?.Invoke(services);
        App.ApplyFont(services.Settings.Current.FontFamily, services.Settings.Current.ListFontSize);

        var site = new Site { Name = "Fake", Host = "127.0.0.1", Port = server.Port, TlsMode = FtpTlsMode.None, RemotePath = "/incoming" };
        services.Sites.AddOrUpdate(site);

        var vm = new MainWindowViewModel(services);
        var window = new MainWindow { DataContext = vm, Width = 1400, Height = 900 };
        window.Show();
        await WaitUntilAsync(() => vm.Right.CurrentPath.Length > 0);
        await vm.Left.ConnectAsync(site);
        await WaitUntilAsync(() => vm.Left.Items.Count > 0);
        return new UiFixture(server, root, services, window, vm);
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        var start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > timeoutMs) throw new TimeoutException("Bedingung nicht erfüllt");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
    }

    public BrowserPaneView Pane(bool left) =>
        Window.GetVisualDescendants().OfType<BrowserPaneView>().Single(p => p.DataContext == (left ? Vm.Left : Vm.Right));

    /// <summary>Center of the row showing <paramref name="name"/>, in window coordinates.</summary>
    public Point RowPoint(bool left, string name)
    {
        Window.UpdateLayout();
        var row = Pane(left).GetVisualDescendants().OfType<DataGridRow>()
            .First(r => r.DataContext is FileEntryViewModel e && e.Name == name);
        return row.TranslatePoint(new Point(40, row.Bounds.Height / 2), Window)!.Value;
    }

    public Point PaneCenter(bool left)
    {
        var pane = Pane(left);
        return pane.TranslatePoint(new Point(pane.Bounds.Width / 2, pane.Bounds.Height / 2), Window)!.Value;
    }

    /// <summary>Real mouse drag: press, move in steps, release.</summary>
    public void Drag(Point from, Point to, Func<bool>? checkWhileOver = null, List<bool>? observed = null)
    {
        Window.MouseMove(from);
        Window.MouseDown(from, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        for (var i = 1; i <= 10; i++)
        {
            Window.MouseMove(new Point(from.X + (to.X - from.X) * i / 10, from.Y + (to.Y - from.Y) * i / 10), RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
        }
        if (checkWhileOver is not null) observed?.Add(checkWhileOver());
        Window.MouseUp(to, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    public async ValueTask DisposeAsync()
    {
        await Services.Engine.StopAsync();
        Window.Close();
        await Services.Connections.DisposeAsync();
        await Server.DisposeAsync();
        try { Directory.Delete(Root, true); } catch (IOException) { }
    }
}

public class MainWindowTests
{
    [AvaloniaFact]
    public async Task Up_From_A_Windows_Root_Shows_All_Drive_Letters_And_Marks_Unavailable_Drives()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows drive list");
        await using var ui = await UiFixture.CreateAsync();
        var pane = ui.Vm.Right;
        var root = Path.GetPathRoot(ui.LocalDir)!;
        await pane.NavigateAsync(root);
        await pane.UpCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(pane.CurrentPath);
        Assert.False(pane.IsBusy);
        Assert.Equal(Directory.GetLogicalDrives().Order(StringComparer.OrdinalIgnoreCase), pane.Items.Select(entry => entry.Name));
        Assert.All(pane.Items, entry =>
        {
            Assert.True(entry.IsDrive);
        });

        // Used space and label follow in the background.
        var system = Assert.Single(pane.Items, entry => entry.Name == root);
        await UiFixture.WaitUntilAsync(() => system.Size > 0);
        Assert.NotEmpty(system.SizeText);
        Assert.Equal(new DriveInfo(root).VolumeLabel, system.Owner);

        // Use a synthetic row to verify the style without requiring an unavailable device on the test machine.
        var unavailable = new FileEntryViewModel(new BrowserEntry("Test drive", true, -1, null), isDrive: true)
        {
            IsDriveUnavailable = true,
        };
        pane.Items.Add(unavailable);
        ui.Window.RequestedThemeVariant = ThemeVariant.Dark;
        var grid = ui.Pane(left: false).Grid;
        grid.ScrollIntoView(unavailable, grid.Columns[0]);
        ui.Window.UpdateLayout();
        var label = Assert.Single(grid.GetVisualDescendants().OfType<TextBlock>(),
            text => text.DataContext == unavailable && text.Classes.Contains("name"));
        Assert.Equal(Color.Parse("#FF7D86"), Assert.IsAssignableFrom<ISolidColorBrush>(label.Foreground).Color);
        Assert.False(string.IsNullOrWhiteSpace(ToolTip.GetTip(label) as string));

        await pane.OpenAsync(Assert.Single(pane.Items, entry => entry.Name == root));
        Assert.Equal(root, pane.CurrentPath);
    }

    [AvaloniaFact]
    public async Task Sort_Order_Survives_Refresh_And_Filter()
    {
        await using var ui = await UiFixture.CreateAsync(server =>
        {
            server.Files["/incoming/c.nfo"] = new byte[50];
            server.Files["/incoming/d.nfo"] = new byte[9];
        });
        var grid = ui.Pane(left: true).Grid;
        ui.Window.UpdateLayout();
        grid.Columns[0].Sort(System.ComponentModel.ListSortDirection.Descending);
        string[] descending = ["d.nfo", "c.nfo", "b.nfo", "Release-GRP"];
        Assert.Equal(descending, Shown());

        await ui.Vm.Left.RefreshAsync();
        Assert.Equal(descending, Shown());
        ui.Vm.Left.Filter = "c";
        Assert.Equal(["c.nfo", "Release-GRP"], Shown());
        ui.Vm.Left.Filter = "";
        Assert.Equal(descending, Shown());

        string[] Shown()
        {
            Dispatcher.UIThread.RunJobs();
            return [.. grid.CollectionView.Cast<FileEntryViewModel>().Select(e => e.Name)];
        }
    }

    [AvaloniaFact]
    public async Task Inserted_Command_Appears_In_The_Settings_Dialog()
    {
        var saved = new CustomCommand { Name = "Mine", Commands = "PWD" };
        await using var ui = await UiFixture.CreateAsync(configure: services => services.Settings.Current.CustomCommands = [saved]);
        var settings = new SettingsViewModel(ui.Services);
        var window = new DackelFxp.App.Views.Dialogs.SettingsWindow { DataContext = settings };
        window.Show();
        var tabs = window.GetVisualDescendants().OfType<TabControl>().First();
        TextBox? box = null;
        for (var i = 0; i < tabs.ItemCount && box is null; i++)
        {
            tabs.SelectedIndex = i;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            box = window.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Text == "PWD");
        }
        Assert.NotNull(box);
        settings.SelectedFtpCommand = settings.AvailableFtpCommands.Single(entry => entry.Command == "CWD");
        settings.AppendFtpCommandCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal($"PWD{Environment.NewLine}CWD %1", box.Text);

        box.Text += " x"; // typing afterwards keeps the inserted command
        Dispatcher.UIThread.RunJobs();
        Assert.Equal($"PWD{Environment.NewLine}CWD %1 x", settings.SelectedCommand!.Commands);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Raw_Change_Of_Directory_Keeps_Path_And_Listing_Together()
    {
        await using var ui = await UiFixture.CreateAsync();
        var pane = ui.Vm.Left;
        await pane.SendCommandsAsync(["CWD /incoming/Release-GRP", "PWD"]);
        await pane.RefreshAsync();
        Assert.Equal("/incoming", pane.CurrentPath);
        Assert.Contains(pane.Items, e => e.Name == "b.nfo");

        // On its own it moves the pane.
        await pane.SendCommandsAsync(["cwd Release-GRP"]);
        Assert.Equal("/incoming/Release-GRP", pane.CurrentPath);
        Assert.Equal("a.rar", Assert.Single(pane.Items).Name);
        await pane.SendCommandsAsync(["CDUP"]);
        Assert.Equal("/incoming", pane.CurrentPath);
    }

    [AvaloniaFact]
    public async Task Commands_That_Change_The_Folder_Refresh_The_Pane()
    {
        await using var ui = await UiFixture.CreateAsync(server => server.Directories["/incoming/empty"] = true);
        var pane = ui.Vm.Left;
        SelectRows(ui, left: true, "empty");
        await pane.RunCustomCommandCommand.ExecuteAsync(new CustomCommand { Name = "Remove", Commands = "RMD %p" });
        Assert.False(ui.Server.Directories.ContainsKey("/incoming/empty"));
        Assert.DoesNotContain(pane.Items, e => e.Name == "empty");

        await pane.SendCommandsAsync(["mkd /incoming/fresh"]);
        Assert.Contains(pane.Items, e => e.Name == "fresh");
        Assert.True(FtpCommandReference.MayChangeFolder("site chmod 644 a"));
        Assert.False(FtpCommandReference.MayChangeFolder("SITE WHO"));
        Assert.False(FtpCommandReference.MayChangeFolder("SITE"));
    }

    [AvaloniaFact]
    public async Task Saved_Delete_Command_Needs_A_Selection()
    {
        await using var ui = await UiFixture.CreateAsync(server => server.Directories["/empty"] = true);
        ui.Services.Dialogs.Owner = ui.Window;
        var pane = ui.Vm.Left;
        await pane.NavigateAsync("/empty");
        var run = pane.RunCustomCommandCommand.ExecuteAsync(new CustomCommand { Name = "Remove", Commands = "RMD %p" });
        await UiFixture.WaitUntilAsync(() => ui.Window.OwnedWindows.Count == 1);
        ui.Window.OwnedWindows[0].Close();
        await run;
        Assert.True(ui.Server.Directories.ContainsKey("/empty"));
    }

    [AvaloniaFact]
    public async Task Top_Commands_Menu_Runs_Built_In_And_Site_Specific_Commands_On_The_Active_Pane()
    {
        await using var secondServer = new FakeFtpServer();
        secondServer.Files["/right-only.txt"] = [1];
        var secondSite = new Site { Name = "Second site", Host = "127.0.0.1", Port = secondServer.Port, TlsMode = FtpTlsMode.None };
        var saved = new CustomCommand { Name = "Right listing", Commands = "LIST -al", SiteId = secondSite.Id };
        await using var ui = await UiFixture.CreateAsync(configure: services => services.Settings.Current.CustomCommands = [saved]);
        ui.Services.Dialogs.Owner = ui.Window;
        ui.Services.Sites.AddOrUpdate(secondSite);
        await ui.Vm.Right.ConnectAsync(secondSite);
        ui.Vm.CommandBar.Target = ui.Vm.Right;
        ui.Vm.Activate(ui.Vm.Left);

        var commands = ui.Window.FindControl<MenuItem>("CommandsMenu")!;
        var builtIns = ui.Window.FindControl<MenuItem>("BuiltInMenu")!;
        var custom = ui.Window.FindControl<MenuItem>("SavedCommandsMenu")!;
        Assert.False(custom.IsEnabled);
        commands.IsSubMenuOpen = true;
        builtIns.IsSubMenuOpen = true;
        var entries = Assert.IsAssignableFrom<IReadOnlyList<FtpCommandInfo>>(builtIns.ItemsSource);
        var listIndex = entries.ToList().FindIndex(entry => entry.Command == "LIST -al");
        await UiFixture.WaitUntilAsync(() => builtIns.ContainerFromIndex(listIndex) is MenuItem { Command: not null });
        var listItem = Assert.IsType<MenuItem>(builtIns.ContainerFromIndex(listIndex));
        var runBuiltIn = Assert.IsAssignableFrom<CommunityToolkit.Mvvm.Input.IAsyncRelayCommand>(listItem.Command);
        await runBuiltIn.ExecuteAsync(listItem.CommandParameter);
        var listing = Assert.Single(ui.Window.OwnedWindows);
        Assert.Contains("b.nfo", Assert.IsType<TextBox>(listing.Content).Text);
        listing.Close();
        builtIns.IsSubMenuOpen = false;

        ui.Vm.Activate(ui.Vm.Right);
        Assert.True(custom.IsEnabled);
        Assert.Same(saved, Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<CustomCommand>>(custom.ItemsSource)));
        commands.IsSubMenuOpen = true;
        custom.IsSubMenuOpen = true;
        await UiFixture.WaitUntilAsync(() => custom.ContainerFromIndex(0) is MenuItem { Command: not null });
        var savedItem = Assert.IsType<MenuItem>(custom.ContainerFromIndex(0));
        var runSaved = Assert.IsAssignableFrom<CommunityToolkit.Mvvm.Input.IAsyncRelayCommand>(savedItem.Command);
        await runSaved.ExecuteAsync(savedItem.CommandParameter);
        listing = Assert.Single(ui.Window.OwnedWindows);
        Assert.Contains("right-only.txt", Assert.IsType<TextBox>(listing.Content).Text);
        listing.Close();
        commands.IsSubMenuOpen = false;

        await ui.Vm.Right.ConnectLocalCommand.ExecuteAsync(null);
        await ui.Vm.Left.ConnectLocalCommand.ExecuteAsync(null);
        Assert.False(builtIns.IsEnabled);
        Assert.False(custom.IsEnabled);
    }

    [AvaloniaFact]
    public async Task Command_Library_Completes_Typed_Commands_And_Executes_A_Listing()
    {
        await using var ui = await UiFixture.CreateAsync();
        ui.Services.Dialogs.Owner = ui.Window;
        ui.Vm.FocusCommandLineCommand.Execute(null);
        var bar = ui.Window.GetVisualDescendants().OfType<DackelFxp.App.Views.CommandBarView>().Single();
        var input = bar.FindControl<TextBox>("Input")!;
        input.Text = "LI";
        input.CaretIndex = 2;
        input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
        Assert.Equal("LIST ", ui.Vm.CommandBar.CommandText);

        input.Text = "LIST -";
        input.CaretIndex = input.Text.Length;
        Assert.Contains("-AR", ui.Vm.CommandBar.CommandHint);
        input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
        Assert.Equal("LIST -al ", ui.Vm.CommandBar.CommandText);

        await ui.Vm.CommandBar.SendCommand.ExecuteAsync(null);
        var listing = Assert.Single(ui.Window.OwnedWindows);
        var text = Assert.IsType<TextBox>(listing.Content);
        Assert.Contains("b.nfo", text.Text);
        listing.Close();

        ui.Vm.OpenCommandLibraryCommand.Execute(null);
        var library = Assert.Single(ui.Window.OwnedWindows);
        Assert.Contains("SITE HELP", Assert.IsType<TextBox>(library.Content).Text);
        library.Close();

        var sftpHint = FtpCommandReference.Suggest("LIST -", sftp: true);
        Assert.Equal("LIST -al ", sftpHint.Completion);
        Assert.Contains("-AR", sftpHint.Hint);
        Assert.DoesNotContain("-L", sftpHint.Hint);
    }

    [AvaloniaFact]
    public async Task Inserting_A_Catalog_Command_Preserves_Saved_Command_Text_Until_Save()
    {
        var saved = new CustomCommand { Name = "My commands", Commands = "PWD", SiteId = Guid.NewGuid() };
        await using var ui = await UiFixture.CreateAsync(configure: services => services.Settings.Current.CustomCommands = [saved]);
        var settings = new SettingsViewModel(ui.Services);
        settings.SelectedFtpCommand = settings.AvailableFtpCommands.Single(entry => entry.Command == "CWD");
        settings.AppendFtpCommandCommand.Execute(null);

        Assert.Equal("PWD", saved.Commands);
        Assert.False(saved.AskForParameter);
        Assert.True(settings.SelectedCommand!.AskForParameter);
        Assert.Equal(["PWD", "CWD /incoming"], settings.SelectedCommand.Expand("/", null, "Test", "/incoming"));
        await settings.SaveCommand.ExecuteAsync(null);
        ui.Services.Settings.Load();
        var reloaded = Assert.Single(ui.Services.Settings.Current.CustomCommands);
        Assert.Equal(saved.SiteId, reloaded.SiteId);
        Assert.Equal($"PWD{Environment.NewLine}CWD %1", reloaded.Commands);
    }

    [AvaloniaFact]
    public async Task View_Remote_File_Shows_Download_Progress_And_Can_Be_Superseded_By_Navigation()
    {
        const string name = "slow-preview.avi";
        await using var ui = await UiFixture.CreateAsync(server =>
        {
            server.RetrChunkDelay = TimeSpan.FromMilliseconds(150);
            server.Files[$"/incoming/{name}"] = new byte[2_000_000];
        });
        SelectRows(ui, left: true, name);
        var view = ui.Vm.Left.ViewEditCommand.ExecuteAsync(null);
        await UiFixture.WaitUntilAsync(() => ui.Vm.Left.IsBusy && ui.Vm.Left.StatusText.Contains(name)
            && ui.Vm.Left.StatusText.Contains(" / ") && ui.Vm.Left.StatusText.Contains("/s")
            && !ui.Vm.Left.StatusText.Contains($" · {DackelFxp.App.Converters.Formats.Bytes(0)}/s"));
        Assert.False(view.IsCompleted);

        await ui.Vm.Left.NavigateAsync("/incoming/Release-GRP");
        await view;
        Assert.Equal("/incoming/Release-GRP", ui.Vm.Left.CurrentPath);
        Assert.DoesNotContain(name, ui.Vm.Left.StatusText);
    }

    [AvaloniaFact]
    public async Task Recursive_Search_Finds_Hidden_Files_And_Queues_A_Download_From_The_Result()
    {
        byte[] data = [7, 8, 9];
        await using var ui = await UiFixture.CreateAsync(server =>
        {
            server.Directories["/incoming/.hidden"] = true;
            server.Files["/incoming/.hidden/Preview.txt"] = data;
        });
        var remote = Assert.IsType<DackelFxp.Core.Browsing.RemoteBrowser>(ui.Vm.Left.Browser);
        var listing = await remote.ListRecursivelyAsync(ui.Vm.Left.CurrentPath, TestContext.Current.CancellationToken);
        Assert.False(listing.IsPartial);
        var model = new RecursiveListingViewModel(listing) { Search = " pREVIEW " };
        var file = Assert.Single(model.Results);
        Assert.Equal("/incoming/.hidden/Preview.txt", file.Path);

        await ui.Vm.Left.RecursiveDownloadHandler!(ui.Vm.Left, remote, file, false, ui.Window);
        var queued = Assert.Single(ui.Services.Queue.Snapshot());
        Assert.Equal(TransferKind.Download, queued.Kind);
        Assert.Equal(file.Path, queued.Source.Path);
        Assert.Equal(Path.Combine(ui.LocalDir, "Preview.txt"), queued.Target.Path);
        Assert.False(File.Exists(queued.Target.Path));
        Assert.Equal("/incoming", ui.Vm.Left.CurrentPath);

        ui.Vm.Queue.Start();
        await UiFixture.WaitUntilAsync(() => ui.Services.Queue.Snapshot().Any(item => item.Status == QueueStatus.Done));
        Assert.Equal(data, await File.ReadAllBytesAsync(queued.Target.Path, TestContext.Current.CancellationToken));
    }

    [AvaloniaFact]
    public async Task Recursive_Search_Keeps_Time_Stamps_And_Status_And_Skips_Unreadable_Folders()
    {
        await using var ui = await UiFixture.CreateAsync(server =>
        {
            server.Directories["/incoming/locked"] = true;
            server.UnlistableDirectories["/incoming/locked"] = true;
        });
        var remote = Assert.IsType<DackelFxp.Core.Browsing.RemoteBrowser>(ui.Vm.Left.Browser);
        var listing = await remote.ListRecursivelyAsync("/incoming", TestContext.Current.CancellationToken);
        Assert.True(listing.IsPartial);
        Assert.Contains(listing.Entries, entry => entry.Path == "/incoming/Release-GRP/a.rar");
        var shown = ui.Vm.Left.AllEntries.Single(entry => entry.Name == "b.nfo").Entry.Modified;
        Assert.NotNull(shown);
        Assert.Equal(shown, listing.Entries.Single(entry => entry.Path == "/incoming/b.nfo").Modified);

        var status = ui.Vm.Left.StatusText;
        ui.Services.Dialogs.Owner = ui.Window;
        await ui.Vm.Left.SearchRecursivelyCommand.ExecuteAsync(null);
        Assert.Single(ui.Window.OwnedWindows).Close();
        Assert.Equal(status, ui.Vm.Left.StatusText);
    }

    [AvaloniaFact]
    public async Task Site_Manager_Shows_And_Keeps_An_Encoding_That_Is_Not_In_The_List()
    {
        await using var ui = await UiFixture.CreateAsync();
        var site = new Site { Name = "Encoding test", Host = "x", Encoding = "windows-1250" };
        ui.Services.Sites.AddOrUpdate(site);
        var vm = new SiteManagerViewModel(ui.Services);
        var window = new DackelFxp.App.Views.Dialogs.SiteManagerWindow { DataContext = vm, Width = 960, Height = 700 };
        window.Show();
        var tabs = window.GetVisualDescendants().OfType<TabControl>().Single();
        void Select(Guid id)
        {
            vm.SelectedNode = vm.Roots.First(n => n.Site?.Id == id);
            Dispatcher.UIThread.RunJobs();
        }
        Select(ui.Vm.Left.Site!.Id);
        ComboBox? box = null;
        for (var i = 0; i < tabs.ItemCount && box is null; i++)
        {
            tabs.SelectedIndex = i;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            box = window.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(c => ReferenceEquals(c.ItemsSource, vm.Encodings));
        }
        Assert.Equal("auto", box!.SelectedItem);
        Select(site.Id);
        Assert.Equal("windows-1250", box.SelectedItem);
        Select(ui.Vm.Left.Site!.Id);
        Assert.Equal("auto", box.SelectedItem);
        Select(site.Id);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal("windows-1250", ui.Services.Sites.Find(site.Id)!.Encoding);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Drag_Remote_Folder_To_Local_Pane_Downloads_It()
    {
        await using var ui = await UiFixture.CreateAsync();
        var observed = new List<bool>();

        ui.Drag(ui.RowPoint(left: true, "Release-GRP"), ui.PaneCenter(left: false), () => ui.Pane(left: false).IsDropHighlighted, observed);

        Assert.Equal([true], observed);
        Assert.False(ui.Pane(left: false).IsDropHighlighted);
        var item = Assert.Single(ui.Services.Queue.Snapshot(), i => i.ParentId is null);
        Assert.Equal(TransferKind.Download, item.Kind);
        // The file exists as soon as the download starts: wait for the item to finish, not just for the file.
        await UiFixture.WaitUntilAsync(() => ui.Services.Queue.Snapshot().Any(i => i.Name == "a.rar" && i.Status == QueueStatus.Done));
        Assert.Equal(2000, new FileInfo(Path.Combine(ui.LocalDir, "Release-GRP", "a.rar")).Length);
    }

    /// <summary>Click a row, then Ctrl+click further rows (multi selection like in a file manager).</summary>
    private static void SelectRows(UiFixture ui, bool left, params string[] names)
    {
        for (var i = 0; i < names.Length; i++)
        {
            var p = ui.RowPoint(left, names[i]);
            var mods = i == 0 ? RawInputModifiers.None : RawInputModifiers.Control;
            ui.Window.MouseDown(p, MouseButton.Left, mods);
            ui.Window.MouseUp(p, MouseButton.Left, mods);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Dragging_A_Multi_Selection_Queues_All_Selected_Items()
    {
        await using var ui = await UiFixture.CreateAsync();
        SelectRows(ui, left: true, "Release-GRP", "b.nfo");
        Assert.Equal(2, ui.Vm.Left.Selection.Count);

        // Drag starts on the first selected row (pressing it must not collapse the selection).
        ui.Drag(ui.RowPoint(left: true, "Release-GRP"), ui.PaneCenter(left: false));

        var top = ui.Services.Queue.Snapshot().Where(i => i.ParentId is null).Select(i => i.Name).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["Release-GRP", "b.nfo"], top);
        await UiFixture.WaitUntilAsync(() => File.Exists(Path.Combine(ui.LocalDir, "b.nfo")) && File.Exists(Path.Combine(ui.LocalDir, "Release-GRP", "a.rar")));
    }

    [AvaloniaFact]
    public async Task Click_Without_Drag_On_Selected_Row_Selects_Only_That_Row()
    {
        await using var ui = await UiFixture.CreateAsync();
        SelectRows(ui, left: true, "Release-GRP", "b.nfo");
        // Click the other row than the last one (two quick clicks on the same row would be a double-click).
        var p = ui.RowPoint(left: true, "Release-GRP");
        ui.Window.MouseDown(p, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        // Pressing keeps the multi selection (a drag could follow) ...
        Assert.Equal(2, ui.Vm.Left.Selection.Count);
        ui.Window.MouseUp(p, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        // ... releasing without a drag selects only the clicked entry.
        Assert.Equal(["Release-GRP"], ui.Vm.Left.Selection.Select(e => e.Name));
    }

    [AvaloniaFact]
    public async Task Drag_Local_File_To_Remote_Pane_Uploads_It()
    {
        await using var ui = await UiFixture.CreateAsync();
        await File.WriteAllBytesAsync(Path.Combine(ui.LocalDir, "up.bin"), new byte[1234], TestContext.Current.CancellationToken);
        await ui.Vm.Right.RefreshAsync();
        await UiFixture.WaitUntilAsync(() => ui.Vm.Right.Items.Any(i => i.Name == "up.bin"));

        ui.Drag(ui.RowPoint(left: false, "up.bin"), ui.PaneCenter(left: true));

        await UiFixture.WaitUntilAsync(() => ui.Server.Files.ContainsKey("/incoming/up.bin"));
        Assert.Equal(1234, ui.Server.Files["/incoming/up.bin"].Length);
    }

    [AvaloniaFact]
    public async Task Drag_Between_Two_Sites_Queues_Fxp()
    {
        await using var other = new FakeFtpServer();
        await using var ui = await UiFixture.CreateAsync();
        var site2 = new Site { Name = "Fake2", Host = "127.0.0.1", Port = other.Port, TlsMode = FtpTlsMode.None };
        ui.Services.Sites.AddOrUpdate(site2);
        await ui.Vm.Right.ConnectAsync(site2);

        ui.Drag(ui.RowPoint(left: true, "b.nfo"), ui.PaneCenter(left: false));

        await UiFixture.WaitUntilAsync(() => other.Files.ContainsKey("/b.nfo"));
        Assert.Equal(TransferKind.Fxp, ui.Services.Queue.Snapshot().Single().Kind);
        Assert.Equal([1, 2, 3], other.Files["/b.nfo"]);
    }

    [AvaloniaFact]
    public async Task Drop_On_Own_Pane_Does_Nothing()
    {
        await using var ui = await UiFixture.CreateAsync();
        var from = ui.RowPoint(left: true, "b.nfo");
        ui.Drag(from, new Point(from.X + 30, from.Y + 120));
        Assert.Empty(ui.Services.Queue.Snapshot());
    }

    [AvaloniaFact]
    public async Task Windows_Have_The_Program_Icon()
    {
        await using var ui = await UiFixture.CreateAsync();
        Assert.NotNull(ui.Window.Icon);
        var settings = new DackelFxp.App.Views.Dialogs.SettingsWindow { DataContext = new SettingsViewModel(ui.Services) };
        settings.Show();
        Assert.NotNull(settings.Icon);
        settings.Close();
    }

    [AvaloniaFact]
    public async Task Site_Manager_Switches_Fields_And_Port_With_The_Protocol()
    {
        await using var ui = await UiFixture.CreateAsync();
        ui.Services.Sites.AddOrUpdate(new Site { Name = "Protocol test", Host = "files.example.org", Port = 21 });
        var vm = new SiteManagerViewModel(ui.Services);
        var window = new DackelFxp.App.Views.Dialogs.SiteManagerWindow { DataContext = vm, Width = 960, Height = 700 };
        window.Show();
        vm.SelectedNode = vm.Roots.SelectMany(Flatten).First(n => n.Site?.Name == "Protocol test");
        Dispatcher.UIThread.RunJobs();

        var port = window.FindControl<NumericUpDown>("PortBox")!;
        var keyFile = window.FindControl<TextBox>("KeyFileBox")!;
        Assert.Equal(21, (int)port.Value!);
        Assert.False(keyFile.IsEffectivelyVisible);
        var clientCert = window.FindControl<TextBox>("ClientCertBox")!;
        Assert.True(clientCert.IsEffectivelyVisible);
        clientCert.Text = "client.pfx";
        Assert.Equal("client.pfx", vm.EditSite!.ClientCertificatePath);
#pragma warning disable CS0618 // Bitmap.Save(string): simple PNG output is enough here
        if (Environment.GetEnvironmentVariable("DACKELFXP_SHOTS") is { } shots)
            window.CaptureRenderedFrame()?.Save(Path.Combine(shots, "site-manager-ftp.png"));
#pragma warning restore CS0618

        vm.Protocol = SiteProtocol.Sftp;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(22, vm.EditSite!.Port);
        Assert.Equal(22, (int)port.Value!);
        Assert.True(keyFile.IsEffectivelyVisible);
        Assert.False(clientCert.IsEffectivelyVisible);
#pragma warning disable CS0618 // Bitmap.Save(string): simple PNG output is enough here
        if (Environment.GetEnvironmentVariable("DACKELFXP_SHOTS") is { } folder)
            window.CaptureRenderedFrame()?.Save(Path.Combine(folder, "site-manager-sftp.png"));
#pragma warning restore CS0618

        vm.Protocol = SiteProtocol.Ftp;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(21, (int)port.Value!);
        Assert.False(keyFile.IsEffectivelyVisible);
        window.Close();

        static IEnumerable<SiteTreeNode> Flatten(SiteTreeNode node) => node.Children.SelectMany(Flatten).Prepend(node);
    }

    private static void Screenshot(Window window, string name)
    {
        Dispatcher.UIThread.RunJobs();
#pragma warning disable CS0618 // Bitmap.Save(string): simple PNG output is enough here
        if (Environment.GetEnvironmentVariable("DACKELFXP_SHOTS") is { } folder) window.CaptureRenderedFrame()?.Save(Path.Combine(folder, name));
#pragma warning restore CS0618
    }

    [AvaloniaFact]
    public async Task Site_Manager_Login_Types_And_Fxp_Switch()
    {
        await using var ui = await UiFixture.CreateAsync();
        var site = new Site { Name = "Options", Host = "files.example.org", User = "me", Password = "pw" };
        ui.Services.Sites.AddOrUpdate(site);
        var vm = new SiteManagerViewModel(ui.Services);
        var window = new DackelFxp.App.Views.Dialogs.SiteManagerWindow { DataContext = vm, Width = 960, Height = 700 };
        window.Show();
        vm.SelectedNode = vm.Roots.First(n => n.Site?.Id == site.Id);
        Dispatcher.UIThread.RunJobs();
        var user = window.FindControl<TextBox>("UserBox")!;
        var password = window.FindControl<TextBox>("PasswordBox")!;
        var login = window.FindControl<ComboBox>("LoginBox")!;
        Assert.Equal((true, true), (user.IsEnabled, password.IsEnabled));

        login.SelectedItem = SiteLoginType.Anonymous;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((false, false), (user.IsEnabled, password.IsEnabled));

        // SSH has no anonymous login.
        vm.Protocol = SiteProtocol.Sftp;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((2, (object?)SiteLoginType.Password), (login.ItemCount, login.SelectedItem));
        vm.Protocol = SiteProtocol.Ftp;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((3, (object?)SiteLoginType.Password), (login.ItemCount, login.SelectedItem));

        login.SelectedItem = SiteLoginType.AskPassword;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((true, false), (user.IsEnabled, password.IsEnabled));
        Screenshot(window, "site-manager-login.png");
        var tabs = window.GetVisualDescendants().OfType<TabControl>().Single();
        tabs.SelectedIndex = 1;
        Screenshot(window, "site-manager-connection.png");
        tabs.SelectedIndex = 2;
        Dispatcher.UIThread.RunJobs();
        window.FindControl<CheckBox>("DisableFxpBox")!.IsChecked = true;
        Screenshot(window, "site-manager-fxp.png");

        await vm.SaveCommand.ExecuteAsync(null);
        var saved = ui.Services.Sites.Find(site.Id)!;
        Assert.Equal((SiteLoginType.AskPassword, "me", "", true), (saved.LoginType, saved.User, saved.Password, saved.DisableFxp));
        window.Close();
    }

    [AvaloniaFact]
    public async Task Password_Dialog_Connects_Site_Without_Stored_Password()
    {
        await using var ui = await UiFixture.CreateAsync();
        ui.Services.Dialogs.Owner = ui.Window;
        ui.Server.RequiredPassword = "typed";
        var site = new Site { Name = "Ask", Host = "127.0.0.1", Port = ui.Server.Port, User = "me", TlsMode = FtpTlsMode.None, RemotePath = "/incoming", LoginType = SiteLoginType.AskPassword };
        ui.Services.Sites.AddOrUpdate(site);
        var connecting = ui.Vm.Right.ConnectAsync(site);
        await UiFixture.WaitUntilAsync(() => ui.Window.OwnedWindows.Count == 1);
        var dialog = ui.Window.OwnedWindows[0];
        dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "typed";
        dialog.GetVisualDescendants().OfType<Button>().First(b => b.IsDefault).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await connecting;
        await UiFixture.WaitUntilAsync(() => ui.Vm.Right.CurrentPath == "/incoming");
        Assert.Contains("PASS typed", ui.Server.ReceivedCommands);
    }

    [AvaloniaFact]
    public async Task Settings_Check_Active_Mode_Values()
    {
        await using var ui = await UiFixture.CreateAsync();
        var vm = new SettingsViewModel(ui.Services);
        foreach (var (ip, min, max, valid) in new[]
                 {
                     ("", 0, 0, true), ("2001:db8::1", 50000, 50000, true), ("1", 0, 0, false), ("my.host.example", 0, 0, false),
                     ("", 0, 50100, false), ("", 50100, 50000, false), (" 203.0.113.5 ", 50000, 50100, true),
                 })
        {
            (vm.Settings.ActiveExternalIp, vm.Settings.ActivePortMin, vm.Settings.ActivePortMax) = (ip, min, max);
            Assert.True(valid == vm.CheckActiveMode() is null, $"{ip} {min}-{max}");
        }
        Assert.Equal("203.0.113.5", vm.Settings.ActiveExternalIp);

        var window = new DackelFxp.App.Views.Dialogs.SettingsWindow { DataContext = vm };
        window.Show();
        window.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
        Screenshot(window, "settings-connection.png");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Client_Certificate_Is_Checked_In_The_Site_Manager()
    {
        await using var ui = await UiFixture.CreateAsync();
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=ui-client", key,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        var locked = Path.Combine(ui.Root, "locked.pfx");
        var open = Path.Combine(ui.Root, "open.pfx");
        File.WriteAllBytes(locked, certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12, "right"));
        File.WriteAllBytes(open, certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12));

        var site = new Site { Name = "Cert", Host = "files.example.org" };
        ui.Services.Sites.AddOrUpdate(site);
        var vm = new SiteManagerViewModel(ui.Services);
        var window = new DackelFxp.App.Views.Dialogs.SiteManagerWindow { DataContext = vm, Width = 960, Height = 700 };
        window.Show();
        vm.SelectedNode = vm.Roots.First(n => n.Site?.Id == site.Id);
        Dispatcher.UIThread.RunJobs();
        var file = window.FindControl<TextBox>("ClientCertBox")!;
        var passphrase = window.FindControl<TextBox>("ClientCertPassphraseBox")!;
        Assert.False(passphrase.IsEnabled); // no certificate, nothing to enter

        file.Text = locked;
        await vm.ClientCertificateCheckTask;
        Assert.True(passphrase.IsEnabled);
        Assert.True(vm.ClientCertificateHasProblem);

        passphrase.Text = "wrong";
        await vm.ClientCertificateCheckTask;
        Assert.True(vm.ClientCertificateHasProblem);
        Shot(window, "site-manager-cert-wrong.png");

        // Saving with a wrong passphrase asks first; "No" keeps the stored site unchanged.
        ui.Services.Dialogs.Owner = ui.Window;
        var saving = vm.SaveCommand.ExecuteAsync(null);
        await UiFixture.WaitUntilAsync(() => ui.Window.OwnedWindows.Count == 1);
        ui.Window.OwnedWindows[0].Close();
        await saving;
        Assert.Equal("", ui.Services.Sites.Find(site.Id)!.ClientCertificatePath);

        passphrase.Text = "right";
        await vm.ClientCertificateCheckTask;
        Assert.False(vm.ClientCertificateHasProblem);
        Assert.Contains("CN=ui-client", vm.ClientCertificateStatus);

        // A file without protection: the old passphrase is dropped and the field is disabled.
        file.Text = open;
        await vm.ClientCertificateCheckTask;
        Dispatcher.UIThread.RunJobs();
        Assert.False(passphrase.IsEnabled);
        Assert.Equal("", passphrase.Text ?? "");
        Assert.False(vm.ClientCertificateHasProblem);
        Shot(window, "site-manager-cert-open.png");

        await vm.SaveCommand.ExecuteAsync(null);
        var saved = ui.Services.Sites.Find(site.Id)!;
        Assert.Equal((open, ""), (saved.ClientCertificatePath, saved.ClientCertificatePassphrase));
        window.Close();

        static void Shot(Window window, string name)
        {
            Dispatcher.UIThread.RunJobs();
#pragma warning disable CS0618 // Bitmap.Save(string): simple PNG output is enough here
            if (Environment.GetEnvironmentVariable("DACKELFXP_SHOTS") is { } folder) window.CaptureRenderedFrame()?.Save(Path.Combine(folder, name));
#pragma warning restore CS0618
        }
    }

    [AvaloniaFact]
    public async Task Middle_Click_Goes_Up_One_Folder()
    {
        await using var ui = await UiFixture.CreateAsync();
        Assert.Equal("/incoming", ui.Vm.Left.CurrentPath);

        var point = ui.PaneCenter(left: true);
        ui.Window.MouseDown(point, MouseButton.Middle);
        ui.Window.MouseUp(point, MouseButton.Middle);

        await UiFixture.WaitUntilAsync(() => ui.Vm.Left.CurrentPath == "/");
    }

    [AvaloniaFact]
    public async Task Back_Button_Returns_To_Previous_Folder()
    {
        await using var ui = await UiFixture.CreateAsync();
        await ui.Vm.Left.NavigateAsync("/incoming/Release-GRP");
        var point = ui.PaneCenter(left: true);
        ui.Window.MouseDown(point, MouseButton.XButton1);
        ui.Window.MouseUp(point, MouseButton.XButton1);
        await UiFixture.WaitUntilAsync(() => ui.Vm.Left.CurrentPath == "/incoming");
    }

    [AvaloniaFact]
    public async Task Links_Are_Sorted_On_Top_When_Enabled()
    {
        await using var ui = await UiFixture.CreateAsync(server => server.Links["/incoming/today"] = "/incoming/Release-GRP");
        // Default: folders first, link among the files (it is not a folder).
        Assert.Equal(["Release-GRP", "b.nfo", "today"], ui.Vm.Left.Items.Select(i => i.Name));

        ui.Services.Settings.Current.SortLinksOnTop = true;
        FileEntryViewModel.SortLinksOnTop = true;
        ui.Vm.Left.Resort();
        Assert.Equal(["today", "Release-GRP", "b.nfo"], ui.Vm.Left.Items.Select(i => i.Name));
        FileEntryViewModel.SortLinksOnTop = false;
    }

    [AvaloniaFact]
    public async Task Opening_A_Remote_Link_Navigates_Into_It()
    {
        await using var ui = await UiFixture.CreateAsync(server => server.Links["/incoming/today"] = "/incoming/Release-GRP");
        var link = ui.Vm.Left.Items.Single(i => i.Name == "today");
        await ui.Vm.Left.OpenAsync(link);
        Assert.Equal("/incoming/Release-GRP", ui.Vm.Left.CurrentPath);
        Assert.Contains(ui.Vm.Left.Items, i => i.Name == "a.rar");
    }

    [AvaloniaFact]
    public async Task Font_Setting_Is_Applied_To_Resources()
    {
        await using var ui = await UiFixture.CreateAsync(configure: s =>
        {
            s.Settings.Current.FontFamily = "Courier New";
            s.Settings.Current.ListFontSize = 16;
        });
        var family = (Avalonia.Media.FontFamily)Application.Current!.Resources["ContentControlThemeFontFamily"]!;
        Assert.Contains("Courier New", family.ToString());
        Assert.Equal(16d, Application.Current.Resources["ListFontSize"]);

        var grid = ui.Pane(left: true).GetVisualDescendants().OfType<DataGrid>().First();
        Assert.Equal(16d, grid.FontSize);
    }

    private static async Task<UiFixture> CreateTypeAheadFixtureAsync() => await UiFixture.CreateAsync(server =>
    {
        server.Directories["/incoming/Bravo"] = true;
        server.Files["/incoming/beta.txt"] = [1];
    });

    private static void Type(UiFixture ui, string text)
    {
        foreach (var c in text) ui.Window.KeyTextInput(c.ToString());
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Typing_In_The_List_Jumps_To_The_Matching_Entry()
    {
        await using var ui = await CreateTypeAheadFixtureAsync();
        Assert.Equal(["Bravo", "Release-GRP", "b.nfo", "beta.txt"], ui.Vm.Left.Items.Select(i => i.Name));
        SelectRows(ui, left: true, "Release-GRP");

        Type(ui, "be");
        Assert.Equal(["beta.txt"], ui.Vm.Left.Selection.Select(i => i.Name));

        Thread.Sleep(1100);
        Type(ui, "r");
        Assert.Equal(["Release-GRP"], ui.Vm.Left.Selection.Select(i => i.Name));
    }

    [AvaloniaFact]
    public async Task Repeating_A_Letter_Cycles_Through_Matching_Entries()
    {
        await using var ui = await CreateTypeAheadFixtureAsync();
        SelectRows(ui, left: true, "Release-GRP");

        Type(ui, "b");
        Assert.Equal("b.nfo", Assert.Single(ui.Vm.Left.Selection).Name);
        Type(ui, "b");
        Assert.Equal("beta.txt", Assert.Single(ui.Vm.Left.Selection).Name);
        Type(ui, "b");
        Assert.Equal("Bravo", Assert.Single(ui.Vm.Left.Selection).Name);
    }

    [AvaloniaFact]
    public async Task Typing_In_The_Path_Box_Does_Not_Jump()
    {
        await using var ui = await CreateTypeAheadFixtureAsync();
        SelectRows(ui, left: true, "Release-GRP");
        var pathBox = ui.Pane(left: true).PathBox;
        pathBox.Focus();
        pathBox.SelectAll();
        Type(ui, "b");
        Assert.Equal("Release-GRP", Assert.Single(ui.Vm.Left.Selection).Name);
        Assert.Equal("b", ui.Vm.Left.PathText);
    }

    private static List<string> VisibleColumns(BrowserPaneView pane) =>
        pane.Grid.Columns.Where(c => c.IsVisible).OrderBy(c => c.DisplayIndex).Select(c => (string)c.Tag!).ToList();

    [AvaloniaFact]
    public async Task Saved_Column_Layout_Is_Applied_Per_Pane()
    {
        await using var ui = await UiFixture.CreateAsync(configure: s => s.Settings.Current.LeftColumns =
        [
            new() { Key = "Size" },
            new() { Key = "Name" },
            new() { Key = "Owner", Visible = false },
            new() { Key = "Date", Width = 200 },
        ]);
        // Permissions is missing in the settings: it is appended.
        Assert.Equal(["Size", "Name", "Date", "Permissions"], VisibleColumns(ui.Pane(left: true)));
        Assert.Equal(200, ui.Pane(left: true).Grid.Columns.Single(c => (string)c.Tag! == "Date").Width.Value);
        Assert.Equal(["Name", "Size", "Date", "Permissions", "Owner"], VisibleColumns(ui.Pane(left: false)));
    }

    [AvaloniaFact]
    public async Task Columns_Can_Be_Hidden_And_Reset()
    {
        await using var ui = await UiFixture.CreateAsync();
        var pane = ui.Pane(left: true);
        var columns = pane.Grid.Columns;

        pane.SetColumnVisible(columns.Single(c => (string)c.Tag! == "Owner"), false);
        columns.Single(c => (string)c.Tag! == "Date").DisplayIndex = 0;
        pane.StoreColumnLayout();
        Assert.Equal(["Date", "Name", "Size", "Permissions"], VisibleColumns(pane));
        var saved = ui.Services.Settings.Current.LeftColumns;
        Assert.Equal(["Date", "Name", "Size", "Permissions", "Owner"], saved.Select(c => c.Key));
        Assert.False(saved.Single(c => c.Key == "Owner").Visible);
        Assert.Empty(ui.Services.Settings.Current.RightColumns);

        // The last visible column stays.
        foreach (var c in columns.ToList()) pane.SetColumnVisible(c, false);
        Assert.Single(VisibleColumns(pane));

        pane.ResetColumns();
        Assert.Equal(["Name", "Size", "Date", "Permissions", "Owner"], VisibleColumns(pane));
        Assert.Empty(ui.Services.Settings.Current.LeftColumns);
    }

    [AvaloniaFact]
    public async Task Right_Click_On_Header_Opens_Column_Menu()
    {
        await using var ui = await UiFixture.CreateAsync();
        var pane = ui.Pane(left: true);
        ui.Window.UpdateLayout();
        var header = pane.GetVisualDescendants().OfType<DataGridColumnHeader>().First(h => h.IsVisible && h.Bounds.Width > 0);
        var p = header.TranslatePoint(new Point(header.Bounds.Width / 2, header.Bounds.Height / 2), ui.Window)!.Value;
        ui.Window.MouseDown(p, MouseButton.Right);
        ui.Window.MouseUp(p, MouseButton.Right);
        Dispatcher.UIThread.RunJobs();

        Assert.NotNull(pane.HeaderMenu);
        Assert.True(pane.HeaderMenu!.IsOpen);
        Assert.False(pane.Grid.ContextMenu!.IsOpen);
        var toggles = pane.HeaderMenu.ItemsSource!.OfType<MenuItem>().Where(m => m.ToggleType == MenuItemToggleType.CheckBox);
        Assert.Equal(["Name", "Größe", "Datum", "Rechte", "Besitzer"], toggles.Select(m => (string)m.Header!));
        pane.HeaderMenu.Close();
    }

    [AvaloniaFact]
    public async Task Settings_Show_The_Storage_Location_Locked_By_Command_Line()
    {
        await using var ui = await UiFixture.CreateAsync();
        var vm = new SettingsViewModel(ui.Services);
        Assert.Equal(Path.Combine(ui.Root, "config"), vm.ConfigFolder);
        // DACKELFXP_CONFIG is set by the fixture: the folder cannot be changed in the UI.
        Assert.False(vm.CanChangeConfigFolder);

        var settings = new DackelFxp.App.Views.Dialogs.SettingsWindow { DataContext = vm };
        settings.Show();
        Dispatcher.UIThread.RunJobs();
        var portable = settings.GetVisualDescendants().OfType<Button>().Single(b => b.Command == vm.MakePortableCommand);
        Assert.False(portable.IsEffectivelyEnabled);
        settings.Close();
    }

    /// <summary>Renders screenshots for manual review; only runs with DACKELFXP_SHOTS=folder.</summary>
    [AvaloniaFact]
#pragma warning disable CS0618 // Bitmap.Save(string): simple PNG output is enough here
    public async Task Screenshots()
    {
        var folder = Environment.GetEnvironmentVariable("DACKELFXP_SHOTS");
        Assert.SkipWhen(folder is null, "DACKELFXP_SHOTS nicht gesetzt");
        await using var ui = await UiFixture.CreateAsync(server => server.Links["/incoming/today"] = "/incoming/Release-GRP",
            s => s.Settings.Current.SortLinksOnTop = true);
        FileEntryViewModel.SortLinksOnTop = true;
        ui.Vm.Left.Resort();
        Dispatcher.UIThread.RunJobs();
        ui.Window.CaptureRenderedFrame()?.Save(Path.Combine(folder!, "main.png"));
        FileEntryViewModel.SortLinksOnTop = false;

        var settings = new DackelFxp.App.Views.Dialogs.SettingsWindow { DataContext = new SettingsViewModel(ui.Services), Width = 900, Height = 620 };
        settings.Show();
        Dispatcher.UIThread.RunJobs();
        settings.CaptureRenderedFrame()?.Save(Path.Combine(folder!, "settings.png"));
        settings.Close();

        await DownloadForStatisticsAsync(ui);
        var statistics = OpenStatistics(ui);
        statistics.CaptureRenderedFrame()?.Save(Path.Combine(folder!, "statistics.png"));
        statistics.Close();
    }

    private static async Task DownloadForStatisticsAsync(UiFixture ui)
    {
        ui.Services.Queue.Add([new QueueItem
        {
            Kind = TransferKind.Download,
            Source = new TransferEndpoint(ui.Vm.Left.Site!.Id, "/incoming/Release-GRP/a.rar", "Fake"),
            Target = new TransferEndpoint(null, Path.Combine(ui.LocalDir, "a.rar")),
        }]);
        ui.Vm.Queue.Start();
        // Rows[1] = today; the view refreshes shortly after the transfer was recorded.
        await UiFixture.WaitUntilAsync(() => ui.Vm.Statistics.Rows.Count > 1 && ui.Vm.Statistics.Rows[1].Download != "–");
    }

    private static DackelFxp.App.Views.Dialogs.StatisticsWindow OpenStatistics(UiFixture ui)
    {
        ui.Services.Dialogs.Owner = ui.Window; // as App.axaml.cs does at startup
        ui.Vm.OpenStatisticsCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        var window = ui.Window.OwnedWindows.OfType<DackelFxp.App.Views.Dialogs.StatisticsWindow>().Single();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [AvaloniaTheory]
    [InlineData("DarkContrast", "#000000", "#FFFFFF")]
    [InlineData("Dark", "#1B1B1B", "#C0DEFF")]
    [InlineData("LightContrast", "#FFFFFF", "#000000")]
    [InlineData("Light", "#F8F8F8", "#00537D")]
    public async Task Themes_Can_Be_Switched_Live(string theme, string background, string selectedText)
    {
        await using var ui = await UiFixture.CreateAsync();
        try
        {
            foreach (var other in SettingsViewModel.Themes) App.ApplyTheme(other);
            App.ApplyTheme(theme);
            var grid = ui.Pane(left: true).Grid;
            grid.SelectedItem = ui.Vm.Left.Items.First(i => i.Name == "b.nfo");
            Dispatcher.UIThread.RunJobs();
            ui.Window.UpdateLayout();

            Assert.Equal(Color.Parse(background), Assert.IsAssignableFrom<ISolidColorBrush>(ui.Window.Background).Color);
            var name = grid.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "b.nfo");
            Assert.Equal(Color.Parse(selectedText), Assert.IsAssignableFrom<ISolidColorBrush>(name.Foreground).Color);
            var header = ui.Pane(left: true).GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("pane-header"));
            Assert.NotNull(header.Background); // a brush missing in one theme would leave it empty
        }
        finally
        {
            App.ApplyTheme("Dark");
        }
    }

    [AvaloniaFact]
    public void System_Theme_Uses_The_Default_Themes()
    {
        var app = Avalonia.Application.Current!;
        try
        {
            App.ApplyTheme("System");
            var light = app.PlatformSettings!.GetColorValues().ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Light;
            Assert.Equal(light ? SoftTheme.Light : SoftTheme.Dark, app.RequestedThemeVariant);
        }
        finally
        {
            App.ApplyTheme("Dark");
        }
    }

    [AvaloniaFact]
    public async Task Statistics_Window_Shows_Recorded_Transfers()
    {
        await using var ui = await UiFixture.CreateAsync();
        await DownloadForStatisticsAsync(ui);

        var stats = ui.Vm.Statistics;
        Assert.Equal("1.95 KB", stats.Rows[1].Download.Replace(',', '.'));
        Assert.Equal("1", stats.Rows[1].Files);
        Assert.Equal(stats.Rows[1].Download, stats.Rows[5].Download); // all time
        Assert.Equal(30, stats.Days.Count);
        Assert.True(stats.Days[^1].HasDownload);
        Assert.Contains(stats.Facts, f => f.Value.StartsWith("1. Fake", StringComparison.Ordinal));

        // Top-level menu entry right before "Help".
        var menu = ui.Window.GetVisualDescendants().OfType<Menu>().First();
        var headers = menu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
        Assert.Equal(headers.IndexOf(UiText.Entries["Menu_Help"].De) - 1, headers.IndexOf(UiText.Entries["Menu_Statistics"].De));

        var window = OpenStatistics(ui);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == stats.Rows[1].Download && t.Bounds.Width > 0);
        ui.Vm.OpenStatisticsCommand.Execute(null); // a second click does not open a second window
        Dispatcher.UIThread.RunJobs();
        Assert.Single(ui.Window.OwnedWindows.OfType<DackelFxp.App.Views.Dialogs.StatisticsWindow>());
        window.Close();
    }
}
