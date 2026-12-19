using System.Security.Cryptography;
using DackelFxp.Core.Updates;

namespace DackelFxp.Core.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dackel-update").FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Program => Path.Combine(_dir, "DackelFxp.exe");

    [Theory]
    [InlineData("1.3.0", "1.3.0.0", false)]
    [InlineData("1.3.0", "1.3.1.0", false)]
    [InlineData("1.10.0", "1.9.9.0", true)]
    [InlineData("2.0.0", "1.3.0.0", true)]
    public async Task Only_A_Newer_Release_Is_An_Update(string latest, string current, bool expected)
    {
        var update = await new UpdateService(new FakeReleases(latest)).CheckAsync(new Version(current), Ct);
        Assert.Equal(expected, update is not null);
        if (update is null) return;
        Assert.Equal("Release notes", update.Notes);
        Assert.Equal($"https://github.com/keksi2k/dackelfxp/releases/tag/v{latest}", update.PageUrl);
        Assert.Equal(OperatingSystem.IsWindows(), update.Package is not null);
    }

    [Theory]
    [InlineData("{\"tag_name\":\"nightly\"}")]
    [InlineData("{\"tag_name\":\"v1.4.0-preview.1\"}")]
    [InlineData("{}")]
    [InlineData("<html>login</html>")]
    public async Task Unusable_Answers_Are_Reported(string json)
    {
        var service = new UpdateService(new FakeReleases { ReleaseJson = json });
        await Assert.ThrowsAsync<UpdateException>(() => service.CheckAsync(new Version(1, 0, 0), Ct));
    }

    [Fact]
    public async Task Packages_Without_Https_Are_Not_Offered()
    {
        var update = await new UpdateService(new FakeReleases { Scheme = "http" }).CheckAsync(new Version(1, 0, 0), Ct);
        Assert.Null(update!.Package);
    }

    [Fact]
    public async Task Download_Unpacks_The_Program_And_Removes_The_Archive()
    {
        var releases = new FakeReleases();
        var last = 0L;
        await new UpdateService(releases).DownloadAsync(Package(releases), UpdateInstaller.StagedFile(Program), new SyncProgress(n => last = n), Ct);
        Assert.Equal("new program", File.ReadAllText(UpdateInstaller.StagedFile(Program)));
        Assert.Equal(releases.Size, last);
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData("tampered")]
    [InlineData("no checksum")]
    [InlineData("truncated")]
    [InlineData("too long")]
    [InlineData("wrong content")]
    [InlineData("not a zip")]
    public async Task A_Bad_Download_Is_Rejected_And_Leaves_Nothing_Behind(string problem)
    {
        var releases = problem == "wrong content" ? new FakeReleases(entry: "Other.exe") : new FakeReleases();
        var package = Package(releases);
        switch (problem)
        {
            case "tampered": releases.Archive[^1] ^= 1; break;
            case "no checksum": releases.Checksums = "nothing here"; break;
            case "truncated": releases.Archive = releases.Archive[..^1]; break;
            case "too long": releases.Archive = [.. releases.Archive, 0]; break;
            case "not a zip":
                releases.Archive = new byte[releases.Size];
                releases.Checksums = $"{Convert.ToHexStringLower(SHA256.HashData(releases.Archive))}  {releases.ArchiveName}";
                break;
        }
        await Assert.ThrowsAsync<UpdateException>(() =>
            new UpdateService(releases).DownloadAsync(package, UpdateInstaller.StagedFile(Program), ct: Ct));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task A_Stalled_Download_Ends()
    {
        var releases = new FakeReleases { Body = new StalledStream() };
        var service = new UpdateService(releases) { StallTimeout = TimeSpan.FromMilliseconds(100) };
        await Assert.ThrowsAsync<UpdateException>(() => service.DownloadAsync(Package(releases), UpdateInstaller.StagedFile(Program), ct: Ct));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Apply_Replaces_The_Program_And_CleanUp_Removes_The_Old_One()
    {
        File.WriteAllText(Program, "current");
        File.WriteAllText(Program + ".old", "leftover");
        File.WriteAllText(UpdateInstaller.StagedFile(Program), "new");
        UpdateInstaller.Apply(Program);
        Assert.Equal("new", File.ReadAllText(Program));
        Assert.Equal("current", File.ReadAllText(Program + ".old"));

        await UpdateInstaller.CleanUpAsync(Program);
        Assert.Equal([Program], Directory.GetFiles(_dir));
    }

    [Fact]
    public void A_Failed_Swap_Keeps_The_Current_Program()
    {
        File.WriteAllText(Program, "current");
        Assert.Throws<FileNotFoundException>(() => UpdateInstaller.Apply(Program));
        Assert.Equal("current", File.ReadAllText(Program));

        Assert.SkipUnless(OperatingSystem.IsWindows(), "Open files can only block a rename on Windows");
        File.WriteAllText(UpdateInstaller.StagedFile(Program), "new");
        using (File.Open(UpdateInstaller.StagedFile(Program), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => UpdateInstaller.Apply(Program));
        Assert.Equal("current", File.ReadAllText(Program));
    }

    private static UpdatePackage Package(FakeReleases releases) => new(releases.ArchiveName,
        new Uri("https://example.invalid/" + releases.ArchiveName), new Uri("https://example.invalid/SHA256SUMS.txt"), releases.Size);

    private sealed class SyncProgress(Action<long> action) : IProgress<long>
    {
        public void Report(long value) => action(value);
    }

    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
