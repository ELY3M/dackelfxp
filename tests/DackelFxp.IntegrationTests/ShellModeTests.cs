using System.Collections.Concurrent;
using System.Diagnostics;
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
using DackelFxp.Ftp.Transfer;
using DackelFxp.Sftp;

namespace DackelFxp.IntegrationTests;

/// <summary>
/// File access through shell commands on SSH servers without SFTP (issue #9). Skipped unless DACKELFXP_IT_NO_SFTP
/// is set: "host[:port]", several separated by commas. Login like in <see cref="SftpTests"/>. The servers need a
/// writable 1 MB file system at /small (see docker/docker-compose.yml).
/// </summary>
public sealed class ShellModeTests
{
    private static readonly string User = Environment.GetEnvironmentVariable("DACKELFXP_IT_SFTP_USER") ?? "dackel";
    private static readonly string Password = Environment.GetEnvironmentVariable("DACKELFXP_IT_SFTP_PASSWORD") ?? "";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Servers =>
        new((Environment.GetEnvironmentVariable("DACKELFXP_IT_NO_SFTP") ?? "").Split(','));

    private static (string Host, int Port) Parse(string server)
    {
        Assert.SkipWhen(server.Length == 0, "DACKELFXP_IT_NO_SFTP not set (SSH server without SFTP required)");
        var parts = server.Split(':');
        return (parts[0], parts.Length > 1 ? int.Parse(parts[1]) : 22);
    }

    private static async Task<SftpRemoteClient> ConnectAsync(string server, ConcurrentQueue<string>? log = null)
    {
        var (host, port) = Parse(server);
        var client = new SftpRemoteClient(new SftpOptions { Host = host, Port = port, User = User, Password = Password, HostKeyValidator = _ => true });
        client.Log += e => log?.Enqueue(e.Text);
        await client.ConnectAsync(Ct);
        return client;
    }

    private static async Task<string> CreateFolderAsync(SftpRemoteClient client)
    {
        var folder = $"{await client.GetWorkingDirectoryAsync(Ct)}/dackelfxp-it-{Guid.NewGuid():N}";
        await client.MakeDirectoryAsync(folder, Ct);
        return folder;
    }

    [Theory, MemberData(nameof(Servers))]
    public async Task Falls_Back_To_Shell_And_Lists(string server)
    {
        var log = new ConcurrentQueue<string>();
        await using var client = await ConnectAsync(server, log);
        Assert.True(client.IsConnected);
        Assert.True(client.UsesShell);
        Assert.Contains(log, text => text.Contains("Shell", StringComparison.OrdinalIgnoreCase));
        Assert.True(await client.TryKeepAliveAsync(Ct));

        var folder = await CreateFolderAsync(client);
        string[] names = ["plain.txt", "with  two spaces", "quote'd \"x\" $HOME `id` \\n;", "Grüße ü.txt", "-rf", ".hidden", "*"];
        foreach (var name in names) await client.UploadAsync(new MemoryStream([1, 2, 3]), $"{folder}/{name}", ct: Ct);
        await client.MakeDirectoryAsync($"{folder}/sub dir", Ct);

        var items = await client.ListAsync(folder, Ct);
        Assert.Equal(folder, client.WorkingDirectory);
        Assert.Equal(names.Append("sub dir").Order(StringComparer.Ordinal), items.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.All(items.Where(i => i.Name != "sub dir"), i => Assert.Equal((FtpItemType.File, 3L), (i.Type, i.Size)));
        Assert.Equal(FtpItemType.Directory, items.Single(i => i.Name == "sub dir").Type);
        Assert.All(items, i => Assert.InRange(i.Modified!.Value, DateTime.Now.AddMinutes(-5), DateTime.Now.AddMinutes(5)));

        Assert.Equal(folder, (await client.BrowseAsync($"{folder}/sub dir/..", null, Ct)).Path);
        Assert.Empty((await client.BrowseAsync($"{folder}/sub dir", null, Ct)).Items);
        Assert.NotEmpty(await client.ListAsync("/dev", Ct)); // device files have no size

        foreach (var name in names) await client.DeleteFileAsync($"{folder}/{name}", Ct);
        await client.RemoveDirectoryAsync($"{folder}/sub dir", Ct);
        await client.RemoveDirectoryAsync(folder, Ct);
        var missing = await Assert.ThrowsAsync<SftpErrorException>(() => client.ListAsync(folder, Ct));
        Assert.True(missing.IsPermanent);
    }

    [Theory, MemberData(nameof(Servers))]
    public async Task File_Operations(string server)
    {
        await using var client = await ConnectAsync(server);
        var folder = await CreateFolderAsync(client);
        var clock = Stopwatch.StartNew();
        var file = $"{folder}/a.bin";
        Assert.Equal(-1, await client.GetSizeAsync(file, Ct));
        await client.UploadAsync(new MemoryStream(), file, ct: Ct);
        Assert.Equal(0, await client.GetSizeAsync(file, Ct));
        Assert.Equal(-1, await client.GetSizeAsync(folder, Ct));

        var stamp = new DateTime(2020, 5, 17, 23, 30, 15, DateTimeKind.Local);
        Assert.True(await client.SetModifiedTimeAsync(file, stamp, Ct));
        Assert.False(await client.SetModifiedTimeAsync("/etc/passwd", stamp, Ct));
        await client.SetPermissionsAsync(file, "640", Ct);
        var item = Assert.Single(await client.ListAsync(folder, Ct));
        Assert.Equal((stamp, "-rw-r-----"), (item.Modified, item.Permissions));

        // An existing target is neither replaced nor moved into.
        await client.UploadAsync(new MemoryStream([1]), $"{folder}/b.bin", ct: Ct);
        Assert.False(await client.TryMakeDirectoryAsync(folder, Ct));
        await Assert.ThrowsAsync<SftpErrorException>(() => client.RenameAsync(file, $"{folder}/b.bin", Ct));
        await Assert.ThrowsAsync<SftpErrorException>(() => client.RenameAsync(file, folder, Ct));
        await client.RenameAsync(file, $"{folder}/c.bin", Ct);
        Assert.Equal(["b.bin", "c.bin"], (await client.ListAsync(folder, Ct)).Select(i => i.Name).Order());

        foreach (var action in new Func<Task>[]
                 {
                     () => client.DownloadAsync(file, new MemoryStream(), ct: Ct),
                     () => client.DownloadAsync(folder, new MemoryStream(), ct: Ct),
                     () => client.DownloadAsync("/dev/zero", new MemoryStream(), ct: Ct),
                     () => client.DeleteFileAsync(file, Ct),
                     () => client.UploadAsync(new MemoryStream(new byte[5_000_000]), "/etc/nope", ct: Ct),
                     () => client.UploadAsync(new MemoryStream(new byte[5_000_000]), $"{folder}/missing/x", ct: Ct),
                 })
            Assert.True((await Assert.ThrowsAsync<SftpErrorException>(action)).IsPermanent);
        Assert.True(client.IsConnected); // failed commands do not end the session
        var proc = new MemoryStream();
        await client.DownloadAsync("/proc/version", proc, ct: Ct); // listed with size 0
        Assert.True(proc.Length > 0);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 20); // nothing waited for a timeout (empty upload, failed open)
        await DeleteFilesAsync(client, folder);
    }

    [Theory, MemberData(nameof(Servers))]
    public async Task Transfers_And_Resume(string server)
    {
        await using var client = await ConnectAsync(server);
        var folder = await CreateFolderAsync(client);
        var path = $"{folder}/big.bin";
        // Larger than two download pieces and not a multiple of the block size.
        var payload = RandomNumberGenerator.GetBytes(2 * 8 * 1024 * 1024 + 1_234_567);

        await client.UploadAsync(new MemoryStream(payload, 0, 5_000_001), path, ct: Ct);
        await Assert.ThrowsAsync<SftpErrorException>(() => client.UploadAsync(new MemoryStream(payload), path, offset: 4_000_000, ct: Ct));
        long position = 0;
        await client.UploadAsync(new MemoryStream(payload), path, 5_000_001, new SyncProgress(p => position = p), ct: Ct);
        Assert.Equal(payload.Length, position);
        Assert.Equal(payload.Length, await client.GetSizeAsync(path, Ct));

        foreach (var offset in new[] { 0, 1, 65_536, 1_000_003, 8 * 1024 * 1024, payload.Length - 1, payload.Length })
        {
            var target = new MemoryStream();
            target.Write(payload, 0, offset);
            await client.DownloadAsync(path, target, offset, new SyncProgress(p => position = p), ct: Ct);
            Assert.True(payload.AsSpan().SequenceEqual(target.ToArray()), $"offset {offset}");
        }
        Assert.Equal(payload.Length, position);

        // Exactly one download piece.
        await client.UploadAsync(new MemoryStream(payload, 0, 8 * 1024 * 1024), path, ct: Ct);
        var exact = new MemoryStream();
        await client.DownloadAsync(path, exact, ct: Ct);
        Assert.True(payload.AsSpan(0, 8 * 1024 * 1024).SequenceEqual(exact.ToArray()));
        await DeleteFilesAsync(client, folder);
    }

    [Theory, MemberData(nameof(Servers))]
    public async Task Cancel_Keeps_The_Session_And_A_Resumable_File(string server)
    {
        await using var client = await ConnectAsync(server);
        var folder = await CreateFolderAsync(client);
        var path = $"{folder}/cancel.bin";
        var payload = RandomNumberGenerator.GetBytes(3_000_000);
        var limiter = new BandwidthLimiter(500_000);

        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.UploadAsync(new MemoryStream(payload), path, limiter: limiter, ct: cts.Token));
        Assert.True(client.IsConnected);
        var size = await client.GetSizeAsync(path, Ct);
        Assert.InRange(size, 65_536, 2_500_000);
        await client.UploadAsync(new MemoryStream(payload), path, size, ct: Ct);

        var clock = Stopwatch.StartNew();
        var partial = new MemoryStream();
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DownloadAsync(path, partial, limiter: limiter, ct: cts.Token));
        Assert.InRange(clock.Elapsed.TotalSeconds, 1, 5);
        Assert.True(client.IsConnected);
        Assert.InRange(partial.Length, 65_536, 2_500_000);
        await client.DownloadAsync(path, partial, partial.Length, ct: Ct);
        Assert.True(payload.AsSpan().SequenceEqual(partial.ToArray()));
        await DeleteFilesAsync(client, folder);
    }

    [Theory, MemberData(nameof(Servers))]
    public async Task Full_Disk_Is_Reported_And_The_Session_Survives(string server)
    {
        await using var client = await ConnectAsync(server);
        var path = $"/small/{Guid.NewGuid():N}";
        var source = new MemoryStream(new byte[60_000_000]);
        var error = await Assert.ThrowsAsync<SftpErrorException>(() => client.UploadAsync(source, path, ct: Ct));
        Assert.Contains("space", error.Message);
        Assert.True(source.Position < source.Length); // stopped early instead of sending everything
        Assert.True(client.IsConnected);
        await client.DeleteFileAsync(path, Ct);
    }

    [Theory, MemberData(nameof(Servers))]
    public async Task Engine_Relays_Both_Ways_And_Remembers_The_Missing_Sftp(string server)
    {
        var (host, port) = Parse(server);
        var root = Directory.CreateTempSubdirectory("dackel-shell").FullName;
        var paths = new AppPaths(Path.Combine(root, "config"));
        var sites = new SiteStore(paths);
        sites.Load();
        var settings = new SettingsStore(paths);
        await using var connections = new ConnectionManager(sites, settings, new TrustingPrompt());
        var log = new ConcurrentQueue<string>();
        connections.Log += e => log.Enqueue(e.Entry.Text);
        var queue = new TransferQueue();
        await using var engine = new TransferEngine(queue, connections, sites, settings);
        await using var ftp = new FakeFtpServer();
        await using var check = await ConnectAsync(server);
        var folder = await CreateFolderAsync(check);
        try
        {
            var ftpSite = new Site { Name = "ftp", Host = "127.0.0.1", Port = ftp.Port, User = "u", Password = "p", TlsMode = FtpTlsMode.None, RetryCount = 0 };
            var shellSite = new Site { Name = "shell", Protocol = SiteProtocol.Sftp, Host = host, Port = port, User = User, Password = Password, RetryCount = 0 };
            sites.AddOrUpdate(ftpSite);
            sites.AddOrUpdate(shellSite);
            var payload = RandomNumberGenerator.GetBytes(10_000_000);
            ftp.Files["/a.bin"] = payload;

            await TransferAsync(new TransferEndpoint(ftpSite.Id, "/a.bin", "ftp"), new TransferEndpoint(shellSite.Id, $"{folder}/a.bin", "shell"));
            await TransferAsync(new TransferEndpoint(shellSite.Id, $"{folder}/a.bin", "shell"), new TransferEndpoint(ftpSite.Id, "/back.bin", "ftp"));
            Assert.True(payload.AsSpan().SequenceEqual(ftp.Files["/back.bin"]));

            // A second parallel connection goes straight to the shell.
            await using (await connections.RentAsync(shellSite, Ct))
            await using (var second = await connections.RentAsync(shellSite, Ct))
                Assert.True(second.Client.IsConnected);
            Assert.Single(log, text => text.Contains("Shell-Befehle") || text.Contains("shell commands"));

            async Task TransferAsync(TransferEndpoint source, TransferEndpoint target)
            {
                queue.Clear();
                queue.Add([new QueueItem { Kind = TransferKind.Fxp, Source = source, Target = target }]);
                var done = new TaskCompletionSource();
                void OnDone() => done.TrySetResult();
                engine.QueueCompleted += OnDone;
                engine.Start();
                await done.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
                engine.QueueCompleted -= OnDone;
                Assert.Equal(QueueStatus.Done, Assert.Single(queue.Snapshot()).Status);
            }
        }
        finally
        {
            await DeleteFilesAsync(check, folder);
            await connections.DisconnectAllAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static async Task DeleteFilesAsync(SftpRemoteClient client, string folder)
    {
        foreach (var item in await client.ListAsync(folder, Ct)) await client.DeleteFileAsync($"{folder}/{item.Name}", Ct);
        await client.RemoveDirectoryAsync(folder, Ct);
    }

    private sealed class TrustingPrompt : ICertificatePrompt
    {
        public Task<CertificateDecision> AskAsync(Site site, X509Certificate2 certificate, SslPolicyErrors errors) =>
            Task.FromResult(CertificateDecision.AcceptOnce);

        public Task<CertificateDecision> AskHostKeyAsync(Site site, SshHostKey key, string? previousKey) =>
            Task.FromResult(CertificateDecision.AcceptOnce);
    }

    /// <summary>Progress&lt;T&gt; posts asynchronously; tests need the value right away.</summary>
    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
