using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DackelFxp.Core.Tests;

/// <summary>Answers like GitHub: latest release, checksum file and archive.</summary>
public sealed class FakeReleases : HttpMessageHandler
{
    public static string Arch => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";

    public FakeReleases(string version = "99.1.0", string program = "new program", string entry = "DackelFxp.exe")
    {
        Version = version;
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry($"DackelFxp-{version}-win-{Arch}/{entry}").Open()))
            writer.Write(program);
        Archive = memory.ToArray();
        Size = Archive.Length;
        Checksums = $"{new string('0', 64)}  other.zip\n{Convert.ToHexStringLower(SHA256.HashData(Archive))}  {ArchiveName}\n";
    }

    public string Version { get; }
    public string ArchiveName => $"DackelFxp-{Version}-win-{Arch}.zip";
    public byte[] Archive { get; set; }
    public long Size { get; set; }
    public string Checksums { get; set; }
    public string? ReleaseJson { get; set; }
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    public string Scheme { get; set; } = "https";
    public Stream? Body { get; set; }
    public int Requests { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests++;
        var path = request.RequestUri!.AbsolutePath;
        HttpContent content = path.EndsWith("/releases/latest") ? new StringContent(ReleaseJson ?? Release(), Encoding.UTF8, "application/json")
            : path.EndsWith(".txt") ? new StringContent(Checksums)
            : Body is not null ? new StreamContent(Body) : new ByteArrayContent(Archive);
        return Task.FromResult(new HttpResponseMessage(Status) { Content = content, RequestMessage = request });
    }

    private string Release() => JsonSerializer.Serialize(new
    {
        tag_name = "v" + Version,
        body = "Release notes",
        assets = new[]
        {
            new { name = ArchiveName, size = Size, browser_download_url = $"{Scheme}://example.invalid/{ArchiveName}" },
            new { name = "SHA256SUMS.txt", size = 1L, browser_download_url = $"{Scheme}://example.invalid/SHA256SUMS.txt" },
        },
    });
}
