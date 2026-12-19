using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DackelFxp.Core.Connections;
using DackelFxp.Core.Infrastructure;
using DackelFxp.Core.Queue;
using DackelFxp.Core.Settings;
using DackelFxp.Core.Sites;
using DackelFxp.Ftp;
using DackelFxp.Ftp.Listing;
using DackelFxp.Ftp.Tests;
using DackelFxp.Sftp;

namespace DackelFxp.IntegrationTests;

/// <summary>
/// Tests against a real SSH/SFTP server. Skipped unless DACKELFXP_IT_SFTP ("host[:port]") is set.
/// Login: DACKELFXP_IT_SFTP_USER plus DACKELFXP_IT_SFTP_PASSWORD and/or DACKELFXP_IT_SFTP_KEY (key file,
/// passphrase in DACKELFXP_IT_SFTP_KEY_PASSPHRASE). All files are created below DACKELFXP_IT_SFTP_DIR
/// (default "/upload") in a fresh folder that is removed afterwards.
/// </summary>
public sealed class SftpTests : IAsyncLifetime
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("DACKELFXP_IT_SFTP");
    private static readonly string User = Environment.GetEnvironmentVariable("DACKELFXP_IT_SFTP_USER") ?? "dackel";
    private static readonly string Password = Environment.GetEnvironmentVariable("DACKELFXP_IT_SFTP_PASSWORD") ?? "";
    private static readonly string Key = Environment.GetEnvironmentVariable("DACKELFXP_IT_SFTP_KEY") ?? "";
    private static readonly string KeyPassphrase = Environment.GetEnvironmentVariable("DACKELFXP_IT_SFTP_KEY_PASSPHRASE") ?? "";
    private static readonly string BaseDir = Environment.GetEnvironmentVariable("DACKELFXP_IT_SFTP_DIR") ?? "/upload";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = $"{BaseDir.TrimEnd('/')}/dackelfxp-it-{Guid.NewGuid():N}";

    private static string Host => Server!.Split(':')[0];
    private static int Port => Server!.Contains(':') ? int.Parse(Server.Split(':')[1]) : 22;

    private static void RequireServer() =>
        Assert.SkipWhen(Server is null, "DACKELFXP_IT_SFTP nicht gesetzt (SFTP-Server nötig)");

    private static SftpRemoteClient Client(SshHostKeyValidator? validator = null, string? password = null) => new(new SftpOptions
    {
        Host = Host,
        Port = Port,
        User = User,
        Password = password ?? Password,
        PrivateKeyPath = Key,
        PrivateKeyPassphrase = KeyPassphrase,
        HostKeyValidator = validator ?? (_ => true),
    });

    public async ValueTask InitializeAsync()
    {
        if (Server is null) return;
        await using var client = Client();
        await client.ConnectAsync(Ct);
        await client.MakeDirectoryAsync(_dir, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Server is null) return;
        await using var client = Client();
        await client.ConnectAsync(CancellationToken.None);
        await DeleteTreeAsync(client, _dir);
    }

    private static async Task DeleteTreeAsync(IRemoteClient client, string path)
    {
        foreach (var item in await client.ListAsync(path, CancellationToken.None))
        {
            var child = $"{path}/{item.Name}";
            if (item.Type == FtpItemType.Directory) await DeleteTreeAsync(client, child);
            else await client.DeleteFileAsync(child, CancellationToken.None);
        }
        await client.RemoveDirectoryAsync(path, CancellationToken.None);
    }

    /// <summary>Dropbear without an sftp-server binary (issue #9), in DACKELFXP_IT_NO_SFTP ("host[:port]").</summary>
    [Fact]
    public async Task Server_Without_Sftp_Reports_Missing_Subsystem()
    {
        var server = Environment.GetEnvironmentVariable("DACKELFXP_IT_NO_SFTP");
        Assert.SkipWhen(server is null, "DACKELFXP_IT_NO_SFTP not set (SSH server without SFTP required)");
        var parts = server!.Split(':');
        await using var client = new SftpRemoteClient(new SftpOptions
        {
            Host = parts[0],
            Port = parts.Length > 1 ? int.Parse(parts[1]) : 22,
            User = User,
            Password = Password,
            HostKeyValidator = _ => true,
        });
        var ex = await Assert.ThrowsAsync<SftpErrorException>(() => client.ConnectAsync(Ct));
        Assert.True(ex.IsPermanent);
        Assert.False(ex.IsLoginFailure);
        Assert.Contains("sftp-server", ex.Message);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Rejected_Host_Key_Fails_Permanently()
    {
        RequireServer();
        SshHostKey? seen = null;
        await using var client = Client(key => { seen = key; return false; });
        var ex = await Assert.ThrowsAsync<SftpErrorException>(() => client.ConnectAsync(Ct));
        Assert.True(ex.IsPermanent);
        Assert.False(client.IsConnected);
        Assert.NotNull(seen);
        Assert.StartsWith("ssh-", seen.Algorithm);
        Assert.Equal(43, seen.Fingerprint.Length); // SHA-256, base64 without padding
    }

    [Fact]
    public async Task Upload_List_Download_Resume_Rename_Delete()
    {
        RequireServer();
        await using var client = Client();
        await client.ConnectAsync(Ct);
        Assert.True(client.IsConnected);
        Assert.StartsWith("/", await client.GetWorkingDirectoryAsync(Ct));

        var payload = RandomNumberGenerator.GetBytes(3_000_000);
        var path = $"{_dir}/rt.bin";
        Assert.Equal(-1, await client.GetSizeAsync(path, Ct));

        // Upload the first part, then resume with the rest from a non-seekable position.
        await client.UploadAsync(new MemoryStream(payload, 0, 1_200_000), path, ct: Ct);
        Assert.Equal(1_200_000, await client.GetSizeAsync(path, Ct));
        long lastProgress = 0;
        await client.UploadAsync(new MemoryStream(payload), path, offset: 1_200_000,
            progress: new SyncProgress(p => lastProgress = p), ct: Ct);
        Assert.Equal(payload.Length, lastProgress);
        Assert.Equal(payload.Length, await client.GetSizeAsync(path, Ct));

        var listing = await client.ListAsync(_dir, Ct);
        Assert.Equal(_dir, client.WorkingDirectory);
        var entry = Assert.Single(listing);
        Assert.Equal(("rt.bin", FtpItemType.File, (long)payload.Length), (entry.Name, entry.Type, entry.Size));
        Assert.Matches("^-[rwx-]{9}$", entry.Permissions!);

        var full = new MemoryStream();
        await client.DownloadAsync(path, full, ct: Ct);
        Assert.Equal(payload, full.ToArray());

        var partial = new MemoryStream();
        partial.Write(payload, 0, 1_000_000);
        await client.DownloadAsync(path, partial, offset: 1_000_000, ct: Ct);
        Assert.Equal(payload, partial.ToArray());

        var stamp = new DateTime(2020, 5, 17, 12, 30, 0, DateTimeKind.Local);
        Assert.True(await client.SetModifiedTimeAsync(path, stamp, Ct));
        Assert.Equal(stamp, (await client.ListAsync(_dir, Ct)).Single().Modified);

        var renamed = $"{_dir}/renamed.bin";
        await client.RenameAsync(path, renamed, Ct);
        Assert.Equal(-1, await client.GetSizeAsync(path, Ct));
        await client.DeleteFileAsync(renamed, Ct);
        Assert.Empty(await client.ListAsync(_dir, Ct));
    }

    [Fact]
    public async Task Directories_And_Errors()
    {
        RequireServer();
        await using var client = Client();
        await client.ConnectAsync(Ct);

        var sub = $"{_dir}/sub";
        Assert.True(await client.TryMakeDirectoryAsync(sub, Ct));
        Assert.False(await client.TryMakeDirectoryAsync(sub, Ct)); // exists
        var listing = await client.ListAsync(_dir, Ct);
        Assert.Contains(listing, i => i.Name == "sub" && i.Type == FtpItemType.Directory);
        Assert.DoesNotContain(listing, i => i.Name is "." or "..");

        await client.ChangeDirectoryAsync(sub + "/..", Ct);
        Assert.Equal(_dir, client.WorkingDirectory);

        var missing = await Assert.ThrowsAsync<SftpErrorException>(() => client.DownloadAsync($"{_dir}/missing.bin", new MemoryStream(), ct: Ct));
        Assert.True(missing.IsPermanent);
        Assert.True(client.IsConnected); // a failed request does not kill the session

        await client.RemoveDirectoryAsync(sub, Ct);
        Assert.Empty(await client.ListAsync(_dir, Ct));
    }

    [Fact]
    public async Task Engine_Relays_Between_Ftp_And_Sftp_Both_Ways()
    {
        RequireServer();
        var root = Directory.CreateTempSubdirectory("dackel-relay").FullName;
        var paths = new AppPaths(Path.Combine(root, "config"));
        var sites = new SiteStore(paths);
        sites.Load();
        var settings = new SettingsStore(paths);
        settings.Current.PreserveTimestamps = false;
        var prompt = new TrustingPrompt();
        await using var connections = new ConnectionManager(sites, settings, prompt);
        var queue = new TransferQueue();
        await using var engine = new TransferEngine(queue, connections, sites, settings);
        await using var ftp = new FakeFtpServer();
        try
        {
            var ftpSite = new Site { Name = "ftp", Host = "127.0.0.1", Port = ftp.Port, User = "u", Password = "p", TlsMode = FtpTlsMode.None, RetryCount = 0 };
            var sftpSite = new Site
            {
                Name = "sftp", Protocol = SiteProtocol.Sftp, Host = Host, Port = Port, User = User, Password = Password,
                PrivateKeyPath = Key, KeyPassphrase = KeyPassphrase, RetryCount = 0,
            };
            sites.AddOrUpdate(ftpSite);
            sites.AddOrUpdate(sftpSite);

            var payload = RandomNumberGenerator.GetBytes(2_500_000);
            ftp.Directories["/rel"] = true;
            ftp.Files["/rel/a.bin"] = payload;
            ftp.Files["/rel/b.txt"] = "hello"u8.ToArray();

            // FTP -> SFTP, a whole directory.
            queue.Add([new QueueItem
            {
                Kind = TransferKind.Fxp, IsDirectory = true,
                Source = new TransferEndpoint(ftpSite.Id, "/rel", "ftp"),
                Target = new TransferEndpoint(sftpSite.Id, $"{_dir}/rel", "sftp"),
            }]);
            await RunAsync(engine);
            Assert.All(queue.Snapshot(), i => Assert.Equal(QueueStatus.Done, i.Status));

            // The host key was asked for once and then trusted for the session.
            Assert.Equal(1, prompt.HostKeyCalls);

            // SFTP -> FTP, back again.
            queue.Clear();
            queue.Add([new QueueItem
            {
                Kind = TransferKind.Fxp,
                Source = new TransferEndpoint(sftpSite.Id, $"{_dir}/rel/a.bin", "sftp"),
                Target = new TransferEndpoint(ftpSite.Id, "/back.bin", "ftp"),
            }]);
            await RunAsync(engine);
            Assert.All(queue.Snapshot(), i => Assert.Equal(QueueStatus.Done, i.Status));
            Assert.Equal(payload, ftp.Files["/back.bin"]);

            await using var check = Client();
            await check.ConnectAsync(Ct);
            var copy = new MemoryStream();
            await check.DownloadAsync($"{_dir}/rel/b.txt", copy, ct: Ct);
            Assert.Equal("hello"u8.ToArray(), copy.ToArray());
        }
        finally
        {
            await connections.DisconnectAllAsync();
            StatsCleanup(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Engine_Relay_Overwrites_Only_After_Source_Starts(bool sourceExists)
    {
        RequireServer();
        var root = Directory.CreateTempSubdirectory("dackel-relay").FullName;
        var paths = new AppPaths(Path.Combine(root, "config"));
        var sites = new SiteStore(paths);
        sites.Load();
        var settings = new SettingsStore(paths);
        settings.Current.FileExists.WhenSmaller = DackelFxp.Core.Rules.ExistsAction.Overwrite;
        await using var connections = new ConnectionManager(sites, settings, new TrustingPrompt());
        var queue = new TransferQueue();
        await using var engine = new TransferEngine(queue, connections, sites, settings);
        await using var ftp = new FakeFtpServer();
        try
        {
            var ftpSite = new Site { Name = "ftp", Host = "127.0.0.1", Port = ftp.Port, User = "u", Password = "p", TlsMode = FtpTlsMode.None, RetryCount = 0 };
            var sftpSite = new Site
            {
                Name = "sftp", Protocol = SiteProtocol.Sftp, Host = Host, Port = Port, User = User, Password = Password,
                PrivateKeyPath = Key, KeyPassphrase = KeyPassphrase, RetryCount = 0,
            };
            sites.AddOrUpdate(ftpSite);
            sites.AddOrUpdate(sftpSite);

            const string sourcePath = "/source.bin";
            if (sourceExists) ftp.Files[sourcePath] = [];
            var targetPath = $"{_dir}/existing.bin";
            var original = new byte[] { 1, 2, 3 };
            await using var check = Client();
            await check.ConnectAsync(Ct);
            using var initial = new MemoryStream(original);
            await check.UploadAsync(initial, targetPath, ct: Ct);

            // The source was listed at 100 bytes before it disappeared or became empty.
            queue.Add([new QueueItem
            {
                Kind = TransferKind.Fxp, Size = 100,
                Source = new TransferEndpoint(ftpSite.Id, sourcePath, "ftp"),
                Target = new TransferEndpoint(sftpSite.Id, targetPath, "sftp"),
            }]);
            await RunAsync(engine);

            Assert.Equal(sourceExists ? QueueStatus.Done : QueueStatus.Failed, Assert.Single(queue.Snapshot()).Status);
            using var actual = new MemoryStream();
            await check.DownloadAsync(targetPath, actual, ct: Ct);
            Assert.Equal(sourceExists ? Array.Empty<byte>() : original, actual.ToArray());
        }
        finally
        {
            await connections.DisconnectAllAsync();
            StatsCleanup(root);
        }
    }

    [Fact]
    public async Task Asked_Password_Is_Asked_Again_After_A_Refusal()
    {
        RequireServer();
        Assert.SkipWhen(Password.Length == 0, "DACKELFXP_IT_SFTP_PASSWORD not set (password login needed)");
        var root = Directory.CreateTempSubdirectory("dackel-ask").FullName;
        try
        {
            var paths = new AppPaths(Path.Combine(root, "config"));
            var prompt = new PasswordPrompt("wrong-" + Password, Password);
            await using var connections = new ConnectionManager(new SiteStore(paths), new SettingsStore(paths), new TrustingPrompt()) { PasswordPrompt = prompt };
            var site = new Site { Name = "ask", Protocol = SiteProtocol.Sftp, Host = Host, Port = Port, User = User, LoginType = SiteLoginType.AskPassword };
            await using (var connection = await connections.RentAsync(site, Ct)) Assert.True(connection.Client.IsConnected);
            Assert.Equal(2, prompt.Errors.Count);
            Assert.Null(prompt.Errors[0]);
            Assert.NotNull(prompt.Errors[1]);
        }
        finally
        {
            StatsCleanup(root);
        }
    }

    private sealed class PasswordPrompt(params string[] answers) : IPasswordPrompt
    {
        public List<string?> Errors { get; } = [];

        public Task<string?> AskAsync(Site site, string? error)
        {
            Errors.Add(error);
            return Task.FromResult(answers.ElementAtOrDefault(Errors.Count - 1));
        }
    }

    [Fact]
    public async Task Browser_Lists_Nested_Hidden_Sftp_Paths()
    {
        RequireServer();
        var folder = $"{_dir}/.hidden";
        var file = $"{folder}/sample.txt";
        await using var client = Client();
        await client.ConnectAsync(Ct);
        await client.MakeDirectoryAsync(folder, Ct);
        using var content = new MemoryStream([1, 2, 3]);
        await client.UploadAsync(content, file, ct: Ct);

        var root = Directory.CreateTempSubdirectory("dackel-listing").FullName;
        var paths = new AppPaths(Path.Combine(root, "config"));
        var sites = new SiteStore(paths);
        sites.Load();
        await using var connections = new ConnectionManager(sites, new SettingsStore(paths), new TrustingPrompt());
        try
        {
            var site = new Site
            {
                Name = "sftp", Protocol = SiteProtocol.Sftp, Host = Host, Port = Port, User = User, Password = Password,
                PrivateKeyPath = Key, KeyPassphrase = KeyPassphrase,
            };
            var browser = new DackelFxp.Core.Browsing.RemoteBrowser(connections, site);
            var listing = await browser.ListRecursivelyAsync(_dir, Ct);
            Assert.False(listing.IsPartial);
            Assert.Contains(listing.Entries, entry => entry.Path == folder && entry.IsDirectory);
            Assert.Contains(listing.Entries, entry => entry.Path == file && entry.Size == 3 && !entry.IsDirectory);
        }
        finally
        {
            await connections.DisconnectAllAsync();
            StatsCleanup(root);
        }
    }

    [Fact]
    public async Task Browse_Reports_Entry_Count_And_Resolves_A_Parent_Without_Changing_The_Client_Directory()
    {
        RequireServer();
        await using var client = Client();
        await client.ConnectAsync(Ct);
        var originalDirectory = client.WorkingDirectory;
        var folder = $"{_dir}/with spaces";
        await client.MakeDirectoryAsync(folder, Ct);
        using var content = new MemoryStream([1, 2, 3]);
        await client.UploadAsync(content, $"{folder}/sample.txt", ct: Ct);

        var counts = new ListingProgress();
        var (path, items) = await client.BrowseAsync(folder, counts, Ct);
        Assert.Equal(folder, path);
        Assert.Equal("sample.txt", Assert.Single(items).Name);
        Assert.Equal(new[] { 1 }, counts.Counts);
        Assert.Equal(originalDirectory, client.WorkingDirectory);
        Assert.Equal(_dir, (await client.BrowseAsync($"{folder}/..", null, Ct)).Path);

        var empty = $"{_dir}/empty";
        await client.MakeDirectoryAsync(empty, Ct);
        var result = await client.BrowseAsync(empty, null, Ct);
        Assert.Equal(empty, result.Path);
        Assert.Empty(result.Items);
    }

    private sealed class ListingProgress : IProgress<int>
    {
        public List<int> Counts { get; } = [];
        public void Report(int value) => Counts.Add(value);
    }

    private static async Task RunAsync(TransferEngine engine)
    {
        var done = new TaskCompletionSource();
        void OnDone() => done.TrySetResult();
        engine.QueueCompleted += OnDone;
        try
        {
            engine.Start();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        }
        finally
        {
            engine.QueueCompleted -= OnDone;
        }
    }

    private static void StatsCleanup(string root)
    {
        try { Directory.Delete(root, true); } catch (IOException) { }
    }

    private sealed class TrustingPrompt : ICertificatePrompt
    {
        public int HostKeyCalls;

        public Task<CertificateDecision> AskAsync(Site site, X509Certificate2 certificate, SslPolicyErrors errors) =>
            Task.FromResult(CertificateDecision.AcceptOnce);

        public Task<CertificateDecision> AskHostKeyAsync(Site site, SshHostKey key, string? previousKey)
        {
            Interlocked.Increment(ref HostKeyCalls);
            return Task.FromResult(CertificateDecision.AcceptOnce);
        }
    }

    /// <summary>Progress&lt;T&gt; posts asynchronously; tests need the value right away.</summary>
    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
