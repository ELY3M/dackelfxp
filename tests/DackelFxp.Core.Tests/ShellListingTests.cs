using DackelFxp.Ftp.Listing;
using DackelFxp.Ftp.Transfer;
using DackelFxp.Sftp;

namespace DackelFxp.Core.Tests;

public class ShellListingTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 5, 0, 0, DateTimeKind.Utc);

    private static FtpListItem Parse(string line) => ShellListing.ParseLine(line, Now) ?? throw new InvalidOperationException(line);

    [Theory]
    [InlineData("-rw-r--r--    1 1000     1000           123 2020-05-17 12:30:15 +0000  two  spaces")] // BusyBox
    [InlineData("-rw-r--r-- 1 1000 1000 123 2020-05-17 12:30:15.123456789 +0000  two  spaces")] // GNU
    public void Full_Time(string line)
    {
        var item = Parse(line);
        Assert.Equal((" two  spaces", FtpItemType.File, 123L), (item.Name, item.Type, item.Size));
        Assert.Equal(new DateTime(2020, 5, 17, 12, 30, 15, DateTimeKind.Utc).ToLocalTime(), item.Modified);
    }

    [Fact]
    public void Short_Time_Is_Utc_And_Old_Entries_Keep_Their_Day()
    {
        Assert.Equal(new DateTime(2026, 12, 20, 4, 11, 0, DateTimeKind.Utc).ToLocalTime(), Parse("drwxr-sr-x    2 0 0   4096 Dec 20 04:11 a b").Modified);
        Assert.Equal(new DateTime(2020, 5, 17), Parse("-rw-r--r--    1 0 0   0 May 17  2020 old").Modified);
    }

    [Fact]
    public void Links_And_Devices()
    {
        var link = Parse("lrwxrwxrwx    1 0        0               13 Dec 20 05:11 fd -> /proc/self/fd");
        Assert.Equal(("fd", FtpItemType.Link, "/proc/self/fd"), (link.Name, link.Type, link.LinkTarget));
        var device = Parse("crw-rw-rw-    1 0        0           1,   3 2026-12-20 05:11:12 +0000 null");
        Assert.Equal(("null", 0L), (device.Name, device.Size));
        Assert.Null(ShellListing.ParseLine("total 16", Now));
    }

    [Fact]
    public void Quoting_And_Chunk_Size()
    {
        Assert.Equal(@"'/a'\''b $x'", ShellSession.Quote("/a'b $x"));
        Assert.Equal(ShellSession.MaxChunk, ShellSession.ChunkSize(null));
        Assert.Equal(65536, ShellSession.ChunkSize(new BandwidthLimiter(1000)));
        Assert.Equal(3 * 65536, ShellSession.ChunkSize(new BandwidthLimiter(0, new BandwidthLimiter(200_000))));
    }
}
