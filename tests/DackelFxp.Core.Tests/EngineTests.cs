using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using DackelFxp.Core.Connections;
using DackelFxp.Core.Infrastructure;
using DackelFxp.Core.Queue;
using DackelFxp.Core.Rules;
using DackelFxp.Core.Settings;
using DackelFxp.Core.Sites;
using DackelFxp.Ftp;
using DackelFxp.Ftp.Tests;
using DackelFxp.Sftp;

namespace DackelFxp.Core.Tests;

public sealed class EngineTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("dackel-engine").FullName;
    private AppPaths _paths = null!;
    private SiteStore _sites = null!;
    private SettingsStore _settings = null!;
    private ConnectionManager _connections = null!;
    private TransferQueue _queue = null!;
    private TransferEngine _engine = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _paths = new AppPaths(Path.Combine(_root, "config"));
        _sites = new SiteStore(_paths);
        _sites.Load();
        _settings = new SettingsStore(_paths);
        _connections = new ConnectionManager(_sites, _settings, new AcceptAll());
        _queue = new TransferQueue();
        _engine = new TransferEngine(_queue, _connections, _sites, _settings);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _engine.DisposeAsync();
        await _connections.DisposeAsync();
        Directory.Delete(_root, true);
    }

    private sealed class AcceptAll : ICertificatePrompt
    {
        public int Calls;
        public Task<CertificateDecision> AskAsync(Site site, X509Certificate2 certificate, SslPolicyErrors errors)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(CertificateDecision.AcceptOnce);
        }
    }

    private Site AddSite(FakeFtpServer server, string name)
    {
        var site = new Site
        {
            Name = name,
            Host = "127.0.0.1",
            Port = server.Port,
            User = "u",
            Password = "p",
            TlsMode = server.Tls ? FtpTlsMode.Explicit : FtpTlsMode.None,
            RetryDelaySeconds = 0,
            RetryCount = 1,
        };
        _sites.AddOrUpdate(site);
        return site;
    }

    private async Task RunQueueAsync()
    {
        var done = new TaskCompletionSource();
        _engine.QueueCompleted += () => done.TrySetResult();
        _engine.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    private static TransferEndpoint Remote(Site site, string path) => new(site.Id, path, site.Name);
    private static TransferEndpoint Local(string path) => new(null, path);

    [Fact]
    public async Task Downloads_Directory_Recursively_With_Skiplist()
    {
        await using var server = new FakeFtpServer();
        server.Directories["/rel"] = true;
        server.Directories["/rel/Sample"] = true;
        server.Files["/rel/a.r00"] = new byte[5000];
        server.Files["/rel/a.sfv"] = [1, 2];
        server.Files["/rel/Thumbs.db"] = [9];
        server.Files["/rel/Sample/s.mkv"] = new byte[100];
        var site = AddSite(server, "src");
        var target = Path.Combine(_root, "dl", "rel");

        _queue.Add([new QueueItem { Kind = TransferKind.Download, IsDirectory = true, Source = Remote(site, "/rel"), Target = Local(target) }]);
        await RunQueueAsync();

        Assert.Equal(5000, new FileInfo(Path.Combine(target, "a.r00")).Length);
        Assert.True(File.Exists(Path.Combine(target, "a.sfv")));
        Assert.True(File.Exists(Path.Combine(target, "Sample", "s.mkv")));
        Assert.False(File.Exists(Path.Combine(target, "Thumbs.db")));

        var items = _queue.Snapshot();
        Assert.All(items, i => Assert.Equal(QueueStatus.Done, i.Status));
        // .sfv has the highest priority: it comes right after the directory item.
        Assert.Equal("a.sfv", items[1].Name);
    }

    [Fact]
    public async Task Uploads_And_Skips_Equal_Existing()
    {
        await using var server = new FakeFtpServer();
        var site = AddSite(server, "dst");
        var local = Path.Combine(_root, "up");
        Directory.CreateDirectory(local);
        File.WriteAllBytes(Path.Combine(local, "new.bin"), new byte[1234]);
        File.WriteAllBytes(Path.Combine(local, "same.bin"), new byte[10]);
        server.Files["/up/same.bin"] = new byte[10];
        server.Directories["/up"] = true;

        _queue.Add([new QueueItem { Kind = TransferKind.Upload, IsDirectory = true, Source = Local(local), Target = Remote(site, "/up") }]);
        await RunQueueAsync();

        Assert.Equal(1234, server.Files["/up/new.bin"].Length);
        var same = _queue.Snapshot().Single(i => i.Name == "same.bin");
        Assert.Equal(QueueStatus.Skipped, same.Status);
    }

    [Fact]
    public async Task Directory_Download_Rejects_Unsafe_Names_From_Server()
    {
        await using var server = new FakeFtpServer();
        server.Directories["/rel"] = true;
        server.Files["/rel/ok.txt"] = [1];
        if (OperatingSystem.IsWindows())
        {
            server.Files[@"/rel/..\..\evil.txt"] = [6, 6, 6];
            server.Files[@"/rel/C:\evil2.txt"] = [6];
        }
        else
        {
            // A backslash is an ordinary file name character on Unix, so use a name that is rejected everywhere.
            server.Files["/rel/\u202Eevil.txt"] = [6, 6, 6];
        }
        var site = AddSite(server, "src");
        var target = Path.Combine(_root, "dl", "a", "rel");

        _queue.Add([new QueueItem { Kind = TransferKind.Download, IsDirectory = true, Source = Remote(site, "/rel"), Target = Local(target) }]);
        await RunQueueAsync();

        Assert.True(File.Exists(Path.Combine(target, "ok.txt")));
        var written = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Where(f => !f.StartsWith(Path.Combine(_root, "config"), StringComparison.OrdinalIgnoreCase));
        Assert.Equal([Path.Combine(target, "ok.txt")], written);
        var dirItem = _queue.Snapshot()[0];
        Assert.Equal(QueueStatus.Skipped, dirItem.Status);
        Assert.Contains("evil.txt", dirItem.Error);
    }

    [Fact]
    public async Task Download_Refuses_Saved_Queue_Item_With_Traversal_Path()
    {
        await using var server = new FakeFtpServer();
        server.Files["/f.bin"] = [1, 2, 3];
        var site = AddSite(server, "src");
        var target = Path.Combine(_root, "dl", "..", "..", "escaped.bin");

        _queue.Add([new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/f.bin"), Target = Local(target), Size = 3 }]);
        await RunQueueAsync();

        Assert.False(File.Exists(target));
        Assert.Equal(QueueStatus.Failed, _queue.Snapshot()[0].Status);
    }

    [Fact]
    public async Task Download_Refuses_Saved_Queue_Item_With_Absolute_Target_From_Server_Name()
    {
        // Queue entry as an older version built it: Path.Combine(target, @"C:\...\evil.bin") is absolute, without "..".
        if (!OperatingSystem.IsWindows()) return;
        await using var server = new FakeFtpServer();
        var target = Path.Combine(_root, "elsewhere", "evil.bin");
        server.Files["/rel/" + target] = [6, 6, 6];
        var site = AddSite(server, "src");

        _queue.Add([new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/rel/" + target), Target = Local(target), Size = 3, ParentId = Guid.NewGuid() }]);
        await RunQueueAsync();

        Assert.False(File.Exists(target));
        Assert.Equal(QueueStatus.Failed, _queue.Snapshot()[0].Status);
    }

    [Fact]
    public async Task Resumes_Partial_Download()
    {
        await using var server = new FakeFtpServer();
        var payload = Enumerable.Range(0, 50_000).Select(i => (byte)i).ToArray();
        server.Files["/f.bin"] = payload;
        var site = AddSite(server, "src");
        var target = Path.Combine(_root, "f.bin");
        File.WriteAllBytes(target, payload[..20_000]);

        _queue.Add([new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/f.bin"), Target = Local(target), Size = payload.Length }]);
        await RunQueueAsync();

        Assert.Equal(payload, File.ReadAllBytes(target));
        Assert.Contains("REST 20000", server.ReceivedCommands);
    }

    [Fact]
    public async Task Reports_Transferred_Bytes_Per_Attempt_For_Statistics()
    {
        await using var server = new FakeFtpServer();
        var payload = new byte[50_000];
        server.Files["/f.bin"] = payload;
        server.Files["/up/x.bin"] = [];
        server.Directories["/up"] = true;
        var site = AddSite(server, "src");
        var target = Path.Combine(_root, "f.bin");
        File.WriteAllBytes(target, payload[..20_000]);
        var local = Path.Combine(_root, "u.bin");
        File.WriteAllBytes(local, new byte[777]);
        var records = new System.Collections.Concurrent.ConcurrentBag<Stats.TransferRecord>();
        _engine.Transferred += records.Add;

        _queue.Add([
            new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/f.bin"), Target = Local(target), Size = payload.Length },
            new QueueItem { Kind = TransferKind.Upload, Source = Local(local), Target = Remote(site, "/up/u.bin") },
            new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/missing.bin"), Target = Local(Path.Combine(_root, "m.bin")) },
        ]);
        await RunQueueAsync();

        var download = Assert.Single(records, r => r.Kind == TransferKind.Download && r.Result == Stats.TransferResult.Ok);
        Assert.Equal(30_000, download.Bytes); // only the resumed part
        Assert.Equal("src", download.SourceSite);
        Assert.Equal("Lokal", download.TargetSite);
        var upload = Assert.Single(records, r => r.Kind == TransferKind.Upload);
        Assert.Equal(777, upload.Bytes);
        Assert.Equal("u.bin", upload.FileName);
        Assert.Contains(records, r => r.Result == Stats.TransferResult.Failed && r.FileName == "missing.bin");
    }

    [Fact]
    public async Task Fxp_Directory_Between_Tls_Sites()
    {
        await using var a = new FakeFtpServer(tls: true) { RequireProtP = true };
        await using var b = new FakeFtpServer(tls: true) { RequireProtP = true };
        a.Directories["/rel"] = true;
        a.Files["/rel/x.rar"] = new byte[70_000];
        a.Files["/rel/x.nfo"] = [1, 2, 3];
        var src = AddSite(a, "A");
        var dst = AddSite(b, "B");

        _queue.Add([new QueueItem { Kind = TransferKind.Fxp, IsDirectory = true, Source = Remote(src, "/rel"), Target = Remote(dst, "/rel") }]);
        await RunQueueAsync();

        Assert.All(_queue.Snapshot(), i => Assert.Equal(QueueStatus.Done, i.Status));
        Assert.Equal(70_000, b.Files["/rel/x.rar"].Length);
        Assert.Equal([1, 2, 3], b.Files["/rel/x.nfo"]);
        Assert.Contains("SSCN ON", a.ReceivedCommands);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Disabled_Fxp_Runs_Through_The_Client(bool disableSource, bool disableTarget)
    {
        await using var a = new FakeFtpServer();
        await using var b = new FakeFtpServer();
        a.Files["/x.bin"] = new byte[70_000];
        var src = AddSite(a, "A");
        var dst = AddSite(b, "B");
        src.DisableFxp = disableSource;
        dst.DisableFxp = disableTarget;

        _queue.Add([new QueueItem { Kind = TransferKind.Fxp, Source = Remote(src, "/x.bin"), Target = Remote(dst, "/x.bin") }]);
        await RunQueueAsync();

        Assert.Equal(QueueStatus.Done, Assert.Single(_queue.Snapshot()).Status);
        Assert.Equal(70_000, b.Files["/x.bin"].Length);
        // FXP would use PORT on one side.
        Assert.DoesNotContain(a.ReceivedCommands.Concat(b.ReceivedCommands), c => c.StartsWith("PORT", StringComparison.Ordinal));
    }

    private sealed class FakePasswordPrompt(params string?[] answers) : IPasswordPrompt
    {
        private int _calls;
        public int Calls => _calls;
        public List<string?> Errors { get; } = [];

        public async Task<string?> AskAsync(Site site, string? error)
        {
            lock (Errors) Errors.Add(error);
            var call = Interlocked.Increment(ref _calls);
            await Task.Delay(100);
            return call <= answers.Length ? answers[call - 1] : null;
        }
    }

    [Fact]
    public async Task Asked_Password_Is_Shared_Retried_And_Never_Stored()
    {
        await using var server = new FakeFtpServer { RequiredPassword = "right-one" };
        var site = AddSite(server, "ask");
        site.LoginType = SiteLoginType.AskPassword;
        site.Password = "old-secret";
        site.MaxConnections = 4;
        _sites.AddOrUpdate(site);
        var prompt = new FakePasswordPrompt("wrong", "right-one", "right-one");
        _connections.PasswordPrompt = prompt;

        // Parallel connections: one prompt for all, a second one after the refusal.
        var rented = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _connections.RentAsync(site, Ct)));
        foreach (var connection in rented) await connection.DisposeAsync();
        Assert.Equal(2, prompt.Calls);
        Assert.Null(prompt.Errors[0]);
        Assert.Contains("530", prompt.Errors[1]);

        var reloaded = new SiteStore(_paths);
        reloaded.Load();
        Assert.Equal((SiteLoginType.AskPassword, ""), (reloaded.Find(site.Id)!.LoginType, reloaded.Find(site.Id)!.Password));

        // Forgotten on disconnect.
        await _connections.DisconnectAsync(site.Id);
        await using (await _connections.RentAsync(site, Ct)) { }
        Assert.Equal(3, prompt.Calls);
    }

    [Fact]
    public async Task Asked_Password_Is_Not_Sent_To_Another_Server()
    {
        await using var first = new FakeFtpServer();
        await using var second = new FakeFtpServer();
        var site = AddSite(first, "ask");
        site.LoginType = SiteLoginType.AskPassword;
        _connections.PasswordPrompt = new FakePasswordPrompt("secret", "other");
        await using var connection = await _connections.RentAsync(site, Ct); // stays in use, so the next one is new
        var moved = site.Clone();
        moved.Port = second.Port;
        await using (await _connections.RentAsync(moved, Ct)) { }
        Assert.Contains("PASS other", second.ReceivedCommands);
        Assert.DoesNotContain("PASS secret", second.ReceivedCommands);
    }

    [Fact]
    public async Task Canceled_Password_Prompt_Stops_The_Queue()
    {
        await using var server = new FakeFtpServer();
        var site = AddSite(server, "ask");
        site.LoginType = SiteLoginType.AskPassword;
        site.MaxConnections = 3;
        _settings.Current.TransferSlots = 3;
        var prompt = new FakePasswordPrompt();
        _connections.PasswordPrompt = prompt;
        var stopped = new TaskCompletionSource();
        var stops = 0;
        _engine.RunningChanged += running =>
        {
            if (running) return;
            Interlocked.Increment(ref stops);
            stopped.TrySetResult();
        };
        _queue.Add(Enumerable.Range(0, 6).Select(i => new QueueItem { Kind = TransferKind.Download, Source = Remote(site, $"/f{i}"), Target = Local(Path.Combine(_root, $"f{i}")) }));
        _engine.Start();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal((1, 1), (prompt.Calls, stops));
        Assert.All(_queue.Snapshot(), i => Assert.Equal((QueueStatus.Pending, 0), (i.Status, i.Attempts)));
    }

    /// <summary>The worker whose prompt was canceled stops its own run, not one that was started in the meantime.</summary>
    [Fact]
    public async Task Canceled_Password_Prompt_Does_Not_Stop_A_Restarted_Queue()
    {
        await using var server = new FakeFtpServer { RequiredPassword = "right" };
        server.Files["/a.bin"] = new byte[10];
        var site = AddSite(server, "ask");
        site.LoginType = SiteLoginType.AskPassword;
        _settings.Current.TransferSlots = 1;
        _connections.PasswordPrompt = new FakePasswordPrompt(null, "right");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _engine.QueueCompleted += () => done.TrySetResult();
        var item = new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/a.bin"), Target = Local(Path.Combine(_root, "a.bin")) };
        var restarted = 0;
        item.PropertyChanged += (_, e) =>
        {
            // Raised by the old worker while it handles the canceled login.
            if (e.PropertyName != nameof(QueueItem.Error) || item.Error is null || Interlocked.Exchange(ref restarted, 1) == 1) return;
            _ = _engine.StopAsync();
            _engine.Start();
        };
        _queue.Add([item]);

        _engine.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal((1, QueueStatus.Done), (restarted, item.Status));
    }

    [Fact]
    public async Task Password_Prompt_Left_Open_By_A_Stopped_Run_Does_Not_Affect_The_Next_One()
    {
        await using var server = new FakeFtpServer();
        server.Files["/b.bin"] = new byte[10];
        var ask = AddSite(server, "ask");
        ask.LoginType = SiteLoginType.AskPassword;
        var other = AddSite(server, "other");
        var target = Path.Combine(_root, "b.bin");
        File.WriteAllBytes(target, [1]);
        _settings.Current.TransferSlots = 1;
        _settings.Current.FileExists = new FileExistsPolicy { WhenSmaller = ExistsAction.Ask };
        var password = new BlockingPasswordPrompt();
        _connections.PasswordPrompt = password;
        var exists = new BlockingExistsPrompt();
        _engine.ExistsPrompt = exists;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _engine.QueueCompleted += () => done.TrySetResult();
        var first = new QueueItem { Kind = TransferKind.Download, Source = Remote(ask, "/a.bin"), Target = Local(Path.Combine(_root, "a.bin")) };
        var second = new QueueItem { Kind = TransferKind.Download, Source = Remote(other, "/b.bin"), Target = Local(target) };
        try
        {
            _queue.Add([first]);
            _engine.Start();
            await password.Asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            await _engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.Equal(QueueStatus.Pending, first.Status);

            _queue.Remove([first]);
            _queue.Add([second]);
            _engine.Start();
            await exists.Asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            password.Answer.SetResult(null);
            await Task.Delay(100, Ct);
            Assert.True(_engine.IsRunning);
        }
        finally
        {
            password.Answer.TrySetResult(null);
            exists.Answer.SetResult(ExistsDecision.Overwrite);
        }
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(QueueStatus.Done, second.Status);
    }

    private sealed class BlockingPasswordPrompt : IPasswordPrompt
    {
        public readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<string?> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string?> AskAsync(Site site, string? error)
        {
            Asked.TrySetResult();
            return Answer.Task;
        }
    }

    [Fact]
    public async Task Anonymous_Login_Ignores_Stored_User()
    {
        await using var server = new FakeFtpServer();
        var site = AddSite(server, "anon");
        site.LoginType = SiteLoginType.Anonymous;
        await using (await _connections.RentAsync(site, Ct)) { }
        Assert.Contains("USER anonymous", server.ReceivedCommands);
        Assert.DoesNotContain("USER u", server.ReceivedCommands);
        Assert.DoesNotContain("PASS p", server.ReceivedCommands);
    }

    [Fact]
    public async Task Download_And_Upload_Have_Separate_Limits()
    {
        await using var server = new FakeFtpServer();
        var site = AddSite(server, "limits");
        (site.DownloadLimitKb, site.UploadLimitKb) = (100, 50);
        Assert.Equal((100 * 1024L, 50 * 1024L), (_connections.GetDownloadLimiter(site).BytesPerSecond, _connections.GetUploadLimiter(site).BytesPerSecond));

        // Changed in the site manager: applies with the next transfer, without a reconnect.
        var edited = site.Clone();
        (edited.DownloadLimitKb, edited.UploadLimitKb) = (0, 70);
        await using (await _connections.RentAsync(edited, Ct)) { }
        Assert.Equal((0L, 70 * 1024L), (_connections.GetDownloadLimiter(edited).BytesPerSecond, _connections.GetUploadLimiter(edited).BytesPerSecond));
    }

    [Fact]
    public async Task Upload_Limit_Slows_Only_Uploads()
    {
        await using var server = new FakeFtpServer();
        var site = AddSite(server, "limits");
        site.UploadLimitKb = 100;
        var local = Path.Combine(_root, "up.bin");
        await File.WriteAllBytesAsync(local, new byte[300 * 1024], Ct);
        server.Files["/down.bin"] = new byte[300 * 1024];

        var records = new System.Collections.Concurrent.ConcurrentBag<Stats.TransferRecord>();
        _engine.Transferred += records.Add;
        _queue.Add([
            new QueueItem { Kind = TransferKind.Upload, Source = Local(local), Target = Remote(site, "/up.bin") },
            new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/down.bin"), Target = Local(Path.Combine(_root, "down.bin")) },
        ]);
        await RunQueueAsync();
        Assert.True(records.Single(r => r.Kind == TransferKind.Upload).Duration > TimeSpan.FromSeconds(1.5));
        Assert.True(records.Single(r => r.Kind == TransferKind.Download).Duration < TimeSpan.FromSeconds(1.5));
    }

    [Fact]
    public async Task Speed_Limit_Of_Older_Versions_Applies_To_Both_Directions()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SitesFile)!);
        await File.WriteAllTextAsync(_paths.SitesFile, """{ "sites": [ { "name": "old", "host": "h", "speedLimitKb": 250 } ] }""", Ct);
        var store = new SiteStore(_paths);
        store.Load();
        var site = Assert.Single(store.Sites);
        Assert.Equal((250, 250, SiteLoginType.Password, true), (site.DownloadLimitKb, site.UploadLimitKb, site.LoginType, site.SupportsFxp));
        site.UploadLimitKb = 10;
        store.Save();
        store.Load();
        Assert.Equal((250, 10), (store.Sites[0].DownloadLimitKb, store.Sites[0].UploadLimitKb));
    }

    [Fact]
    public void Connection_Options_Contain_Active_Mode_And_Login_Commands()
    {
        (_settings.Current.ActiveExternalIp, _settings.Current.ActivePortMin, _settings.Current.ActivePortMax) = ("203.0.113.5", 5000, 5010);
        var options = _connections.CreateOptions(new Site { LoginCommands = " SITE A \r\n\r\nSITE B\n" }, "pw");
        Assert.Equal(("203.0.113.5", 5000, 5010, "pw"), (options.ActiveExternalIp, options.ActivePortMin, options.ActivePortMax, options.Password));
        Assert.Equal(["SITE A", "SITE B"], options.LoginCommands);
    }

    [Fact]
    public async Task Missing_File_Fails_Without_Endless_Retry()
    {
        await using var server = new FakeFtpServer();
        var site = AddSite(server, "src");
        _queue.Add([new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/nope"), Target = Local(Path.Combine(_root, "nope")) }]);
        await RunQueueAsync();

        var item = Assert.Single(_queue.Snapshot());
        Assert.Equal(QueueStatus.Failed, item.Status);
        Assert.Contains("550", item.Error);
    }

    [Fact]
    public async Task Unreachable_Site_Retries_Then_Fails()
    {
        var site = new Site { Name = "dead", Host = "127.0.0.1", Port = 1, TlsMode = FtpTlsMode.None, RetryCount = 2, RetryDelaySeconds = 0 };
        _sites.AddOrUpdate(site);
        _queue.Add([new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/x"), Target = Local(Path.Combine(_root, "x")) }]);
        await RunQueueAsync();

        var item = Assert.Single(_queue.Snapshot());
        Assert.Equal(QueueStatus.Failed, item.Status);
        Assert.Equal(3, item.Attempts);
    }

    [Fact]
    public async Task Site_Store_Encrypts_Passwords_On_Disk()
    {
        _sites.AddOrUpdate(new Site { Name = "s", Host = "h", Password = "topsecret" });
        Assert.DoesNotContain("topsecret", await File.ReadAllTextAsync(_paths.SitesFile, Ct));

        var reloaded = new SiteStore(_paths);
        reloaded.Load();
        Assert.Equal("topsecret", reloaded.Sites.Single(s => s.Name == "s").Password);

        reloaded.SetMasterPassword("master");
        var locked = new SiteStore(_paths);
        locked.Load();
        Assert.True(locked.UsesMasterPassword);
        Assert.False(locked.Unlock("wrong"));
        Assert.True(locked.Unlock("master"));
        Assert.Equal("topsecret", locked.Sites.Single(s => s.Name == "s").Password);
    }

    [Fact]
    public async Task Site_Store_Keeps_Sftp_Settings_And_Encrypts_Passphrase()
    {
        _sites.AddOrUpdate(new Site
        {
            Name = "ssh", Protocol = SiteProtocol.Sftp, Host = "h", Port = 22,
            PrivateKeyPath = "/keys/id_ed25519", KeyPassphrase = "keysecret", TrustedHostKey = "ssh-ed25519 SHA256:abc",
        });
        Assert.DoesNotContain("keysecret", await File.ReadAllTextAsync(_paths.SitesFile, Ct));

        var reloaded = new SiteStore(_paths);
        reloaded.Load();
        var site = reloaded.Sites.Single(s => s.Name == "ssh");
        Assert.True(site.IsSftp);
        Assert.Equal(("/keys/id_ed25519", "keysecret", "ssh-ed25519 SHA256:abc"), (site.PrivateKeyPath, site.KeyPassphrase, site.TrustedHostKey));
        Assert.Equal("keysecret", site.Clone().KeyPassphrase);
    }

    [Fact]
    public async Task Sftp_Unusable_Key_File_Fails_Permanently_Without_Retries()
    {
        var keyFile = Path.Combine(_root, "broken.key");
        await File.WriteAllTextAsync(keyFile, "-----BEGIN OPENSSH PRIVATE KEY-----\nnot a key\n-----END OPENSSH PRIVATE KEY-----\n", Ct);
        var site = new Site { Name = "ssh", Protocol = SiteProtocol.Sftp, Host = "127.0.0.1", Port = 1, PrivateKeyPath = keyFile, RetryCount = 3, RetryDelaySeconds = 0 };
        _sites.AddOrUpdate(site);
        _queue.Add([new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/x"), Target = Local(Path.Combine(_root, "x")) }]);
        await RunQueueAsync();

        var item = Assert.Single(_queue.Snapshot());
        Assert.Equal(QueueStatus.Failed, item.Status);
        Assert.Equal(1, item.Attempts);

        await using var client = new SftpRemoteClient(new SftpOptions { Host = "127.0.0.1", Port = 1, PrivateKeyPath = Path.Combine(_root, "missing.key") });
        var missing = await Assert.ThrowsAsync<SftpErrorException>(() => client.ConnectAsync(Ct));
        Assert.True(missing.IsPermanent);
    }

    [Fact]
    public async Task Site_Store_Encrypts_Client_Certificate_Passphrase()
    {
        _sites.AddOrUpdate(new Site { Name = "cert", Host = "h", ClientCertificatePath = "/keys/client.pfx", ClientCertificatePassphrase = "certsecret" });
        Assert.DoesNotContain("certsecret", await File.ReadAllTextAsync(_paths.SitesFile, Ct));

        var reloaded = new SiteStore(_paths);
        reloaded.Load();
        var site = reloaded.Sites.Single(s => s.Name == "cert");
        Assert.Equal(("/keys/client.pfx", "certsecret"), (site.ClientCertificatePath, site.ClientCertificatePassphrase));
        Assert.Equal("certsecret", site.Clone().ClientCertificatePassphrase);
    }

    [Fact]
    public async Task Unusable_Client_Certificate_Fails_Permanently_Without_Retries()
    {
        var site = new Site { Name = "cert", Host = "127.0.0.1", Port = 1, ClientCertificatePath = Path.Combine(_root, "missing.pfx"), RetryCount = 3, RetryDelaySeconds = 0 };
        _sites.AddOrUpdate(site);
        _queue.Add([new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/x"), Target = Local(Path.Combine(_root, "x")) }]);
        await RunQueueAsync();

        var item = Assert.Single(_queue.Snapshot());
        Assert.Equal((QueueStatus.Failed, 1), (item.Status, item.Attempts));
    }

    [Fact]
    public void Queue_Save_Load_And_Move()
    {
        var items = Enumerable.Range(0, 3).Select(i => new QueueItem
        {
            Kind = TransferKind.Download,
            Source = new TransferEndpoint(Guid.NewGuid(), "/f" + i, "S"),
            Target = Local("/tmp/f" + i),
        }).ToList();
        _queue.Add(items);
        _queue.Move([items[2]], int.MinValue);
        Assert.Equal("f2", _queue.Snapshot()[0].Name);
        _queue.Move([items[2]], 1);
        Assert.Equal("f2", _queue.Snapshot()[1].Name);

        var file = Path.Combine(_root, "q.json");
        _queue.Save(file);
        var other = new TransferQueue();
        other.Load(file);
        Assert.Equal(_queue.Snapshot().Select(i => i.Source.Path), other.Snapshot().Select(i => i.Source.Path));
    }

    private List<QueueItem> SlowDownloads(FakeFtpServer server, Site site, int count)
    {
        server.RetrDelay = TimeSpan.FromMilliseconds(400);
        var items = new List<QueueItem>();
        for (var i = 0; i < count; i++)
        {
            server.Files[$"/f{i}.bin"] = new byte[100];
            items.Add(new QueueItem { Kind = TransferKind.Download, Source = Remote(site, $"/f{i}.bin"), Target = Local(Path.Combine(_root, "par", $"f{i}.bin")) });
        }
        return items;
    }

    [Fact]
    public async Task Runs_As_Many_Transfers_In_Parallel_As_Configured()
    {
        await using var server = new FakeFtpServer();
        var site = AddSite(server, "src");
        site.MaxConnections = 8;
        _settings.Current.TransferSlots = 4;
        _queue.Add(SlowDownloads(server, site, 8));
        await RunQueueAsync();
        Assert.Equal(4, server.MaxConcurrentRetr);
    }

    [Fact]
    public async Task Site_Connection_Limit_Caps_Parallel_Transfers()
    {
        await using var server = new FakeFtpServer();
        var site = AddSite(server, "src");
        site.MaxConnections = 2;
        _settings.Current.TransferSlots = 5;
        _queue.Add(SlowDownloads(server, site, 6));
        await RunQueueAsync();
        Assert.Equal(2, server.MaxConcurrentRetr);
    }

    [Fact]
    public async Task Raised_Site_Limit_Applies_Without_Reconnect()
    {
        await using var server = new FakeFtpServer();
        var site = AddSite(server, "src");
        site.MaxConnections = 1;
        // The pool is created with the old limit ...
        await using (await _connections.RentAsync(site, Ct)) { }
        // ... then the user raises it in the site manager (the store gets a new Site object).
        var edited = site.Clone();
        edited.MaxConnections = 4;
        _sites.AddOrUpdate(edited);
        _settings.Current.TransferSlots = 4;
        _queue.Add(SlowDownloads(server, edited, 8));
        await RunQueueAsync();
        Assert.Equal(4, server.MaxConcurrentRetr);
    }

    [Fact]
    public async Task Changing_Slots_While_Running_Takes_Effect()
    {
        await using var server = new FakeFtpServer();
        var site = AddSite(server, "src");
        site.MaxConnections = 8;
        _settings.Current.TransferSlots = 1;
        _queue.Add(SlowDownloads(server, site, 10));
        var done = new TaskCompletionSource();
        _engine.QueueCompleted += () => done.TrySetResult();
        _engine.Start();
        await Task.Delay(200, Ct);
        _settings.Current.TransferSlots = 3;
        _engine.ApplySlotCount();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(3, server.MaxConcurrentRetr);
    }

    [Fact]
    public async Task Finished_Items_Are_Removed_When_Enabled()
    {
        await using var server = new FakeFtpServer();
        server.Files["/ok.bin"] = [1];
        server.Directories["/dir"] = true;
        server.Files["/dir/x.bin"] = [2];
        var site = AddSite(server, "src");
        _settings.Current.RemoveFinishedItems = true;
        _queue.Add(
        [
            new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/ok.bin"), Target = Local(Path.Combine(_root, "rm", "ok.bin")) },
            new QueueItem { Kind = TransferKind.Download, IsDirectory = true, Source = Remote(site, "/dir"), Target = Local(Path.Combine(_root, "rm", "dir")) },
            new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/missing"), Target = Local(Path.Combine(_root, "rm", "missing")) },
        ]);
        await RunQueueAsync();

        // Only the failed transfer stays visible.
        var left = Assert.Single(_queue.Snapshot());
        Assert.Equal("missing", left.Name);
        Assert.True(File.Exists(Path.Combine(_root, "rm", "dir", "x.bin")));
    }

    /// <summary>
    /// Several workers see the empty queue at the same moment. Only one of them may complete the run;
    /// a late one must not stop a run that was started in the meantime.
    /// </summary>
    [Fact]
    public async Task Restarting_Right_After_Completion_Runs_The_New_Items()
    {
        _settings.Current.TransferSlots = 8;
        var changes = new ConcurrentQueue<bool>();
        _engine.RunningChanged += changes.Enqueue;
        var completions = 0;
        _engine.QueueCompleted += () => Interlocked.Increment(ref completions);
        for (var round = 1; round <= 2000; round++)
        {
            // Fails at once (unknown site), so the run consists of scheduling only.
            var item = new QueueItem { Kind = TransferKind.Download, Source = Remote(new Site(), "/a.bin"), Target = Local(Path.Combine(_root, "a.bin")) };
            _queue.Add([item]);
            _engine.Start();
            // Spins instead of awaiting: the next start must follow at once to meet a late worker.
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref completions) >= round, TimeSpan.FromSeconds(30)));

            Assert.Equal((round, QueueStatus.Failed), (round, item.Status));
            Assert.Equal((round, round), (round, Volatile.Read(ref completions)));
            Assert.Equal([true, false], changes);
            changes.Clear();
            _queue.Remove([item]);
        }
        await Task.Delay(50, Ct);
        Assert.Equal(2000, Volatile.Read(ref completions));
        Assert.Empty(changes);
    }

    [Fact]
    public async Task Starting_While_The_Previous_Run_Still_Stops_Processes_The_Queue()
    {
        await using var server = new FakeFtpServer();
        server.Files["/a.bin"] = new byte[10];
        var site = AddSite(server, "src");
        var target = Path.Combine(_root, "a.bin");
        File.WriteAllBytes(target, [1]);
        _settings.Current.TransferSlots = 1;
        _settings.Current.FileExists = new FileExistsPolicy { WhenSmaller = ExistsAction.Ask };
        var prompt = new BlockingExistsPrompt();
        _engine.ExistsPrompt = prompt;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _engine.ItemFailed += (_, _) => failed.TrySetResult();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _engine.QueueCompleted += () => done.TrySetResult();
        var blocked = new QueueItem { Kind = TransferKind.Download, Source = Remote(site, "/a.bin"), Target = Local(target) };
        var next = new QueueItem { Kind = TransferKind.Download, Source = Remote(new Site(), "/b.bin"), Target = Local(Path.Combine(_root, "b.bin")) };
        _queue.Add([blocked, next]);

        _engine.Start();
        await prompt.Asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        // The open prompt keeps the old worker alive, so the stop cannot finish yet.
        var stopping = _engine.StopAsync();
        try
        {
            _engine.Start();
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.False(stopping.IsCompleted);
        }
        finally
        {
            // Also after a failure: disposing the engine waits for the worker.
            prompt.Answer.SetResult(ExistsDecision.Overwrite);
        }
        await stopping.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal((QueueStatus.Done, QueueStatus.Failed), (blocked.Status, next.Status));
        Assert.Equal(10, new FileInfo(target).Length);
    }

    private sealed class BlockingExistsPrompt : IFileExistsPrompt
    {
        public readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<ExistsDecision?> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ExistsDecision?> AskAsync(QueueItem item, long sourceSize, long targetSize)
        {
            Asked.TrySetResult();
            return Answer.Task;
        }
    }
}
