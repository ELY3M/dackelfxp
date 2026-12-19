using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using DackelFxp.Ftp;

namespace DackelFxp.Core.Updates;

/// <summary>A release that is newer than the running program.</summary>
/// <param name="Package">Archive for an in-place update; null if this release offers none for this system.</param>
public sealed record UpdateInfo(Version Version, string Notes, UpdatePackage? Package)
{
    /// <summary>Built from the version, never taken from the server response: it is opened in the browser.</summary>
    public string PageUrl => $"{UpdateService.ReleasesPage}/tag/v{Version}";
}

public sealed record UpdatePackage(string Name, Uri Url, Uri ChecksumsUrl, long Size);

/// <summary>The update cannot be used (bad checksum, unexpected content, stalled download).</summary>
public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Looks for new releases on GitHub and downloads them. Sends nothing but the request itself.</summary>
public sealed class UpdateService
{
    public const string ReleasesPage = "https://github.com/keksi2k/dackelfxp/releases";
    private const string LatestRelease = "https://api.github.com/repos/keksi2k/dackelfxp/releases/latest";
    private const string ChecksumsName = "SHA256SUMS.txt";
    private const string ProgramName = "DackelFxp.exe";
    private const long MaxPackageSize = 500L * 1024 * 1024;

    private readonly HttpClient _http;

    public UpdateService(HttpMessageHandler? handler = null)
    {
        // Covers the request up to the response headers; downloads have their own stall timeout.
        _http = new HttpClient(handler ?? new SocketsHttpHandler()) { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DackelFXP", null));
    }

    /// <summary>Longest pause between two blocks of a download.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Returns the latest release if it is newer than <paramref name="current"/>, otherwise null.</summary>
    public async Task<UpdateInfo?> CheckAsync(Version current, CancellationToken ct = default)
    {
        Release? release;
        try { release = await _http.GetFromJsonAsync<Release>(LatestRelease, ct).ConfigureAwait(false); }
        catch (System.Text.Json.JsonException ex) { throw new UpdateException(Lang.T("Unerwartete Antwort von GitHub", "Unexpected response from GitHub"), ex); }
        if (release is null || ParseTag(release.TagName) is not { } version)
            throw new UpdateException(Lang.T("Unerwartete Antwort von GitHub", "Unexpected response from GitHub"));
        return version > Normalize(current) ? new UpdateInfo(version, release.Body ?? "", FindPackage(release, version)) : null;
    }

    /// <summary>"v1.2.3" or "1.2.3"; null for anything else.</summary>
    public static Version? ParseTag(string? tag)
    {
        var text = tag is ['v' or 'V', ..] ? tag[1..] : tag;
        return Version.TryParse(text, out var version) && version.Build >= 0 && version.Revision < 0 ? version : null;
    }

    /// <summary>Assembly versions have four parts, releases three.</summary>
    public static Version Normalize(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));

    private static UpdatePackage? FindPackage(Release release, Version version)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        var archive = Find($"DackelFxp-{version}-win-{arch}.zip");
        var checksums = Find(ChecksumsName);
        return archive is { Size: > 0 and <= MaxPackageSize } && checksums is not null
            ? new UpdatePackage(archive.Name!, archive.Url!, checksums.Url!, archive.Size) : null;

        Asset? Find(string name) => release.Assets?.FirstOrDefault(a => a.Name == name && a.Url is { IsAbsoluteUri: true, Scheme: "https" });
    }

    /// <summary>
    /// Downloads the package, compares its checksum and unpacks the program to <paramref name="targetFile"/>.
    /// Leaves no files behind if anything fails.
    /// </summary>
    public async Task DownloadAsync(UpdatePackage package, string targetFile, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        var archiveFile = targetFile + ".zip";
        try
        {
            // Creating the file first reports a missing write permission before anything is downloaded.
            await using var archive = new FileStream(archiveFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            var expected = ParseChecksum(await _http.GetStringAsync(package.ChecksumsUrl, ct).ConfigureAwait(false), package.Name)
                ?? throw new UpdateException(Lang.T("Für das Update gibt es keine Prüfsumme", "There is no checksum for the update"));

            var actual = await CopyAsync(package, archive, progress, ct).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                throw new UpdateException(Lang.T("Die Prüfsumme des Updates stimmt nicht", "The checksum of the update does not match"));

            archive.Position = 0;
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
            var program = zip.Entries.SingleOrDefault(e => e.Name == ProgramName)
                ?? throw new UpdateException(Lang.T($"Das Archiv enthält keine {ProgramName}", $"The archive does not contain {ProgramName}"));
            await using var source = program.Open();
            await using var target = new FileStream(targetFile, FileMode.Create, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(target, ct).ConfigureAwait(false);
            target.Flush(flushToDisk: true);
        }
        catch (Exception ex)
        {
            UpdateInstaller.TryDelete(targetFile);
            if (ex is InvalidDataException) throw new UpdateException(Lang.T("Das Archiv ist beschädigt", "The archive is damaged"), ex);
            throw;
        }
        finally
        {
            UpdateInstaller.TryDelete(archiveFile);
        }
    }

    private async Task<byte[]> CopyAsync(UpdatePackage package, Stream target, IProgress<long>? progress, CancellationToken ct)
    {
        using var response = await _http.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[128 * 1024];
        long total = 0;
        while (true)
        {
            stall.CancelAfter(StallTimeout);
            int read;
            try { read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new UpdateException(Lang.T("Der Download ist stehen geblieben", "The download has stalled"));
            }
            if (read == 0) break;
            total += read;
            if (total > package.Size) break; // longer than announced: the checksum cannot match either
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            progress?.Report(total);
        }
        if (total != package.Size)
            throw new UpdateException(Lang.T("Der Download ist unvollständig", "The download is incomplete"));
        return hash.GetHashAndReset();
    }

    /// <summary>Finds the SHA-256 of a file in the output format of sha256sum ("hash  name").</summary>
    internal static byte[]? ParseChecksum(string checksums, string name)
    {
        foreach (var line in checksums.Split('\n'))
        {
            if (line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is not [{ Length: 64 } hex, var file]) continue;
            if (file.TrimStart('*') != name) continue;
            try { return Convert.FromHexString(hex); }
            catch (FormatException) { return null; }
        }
        return null;
    }

    private sealed record Release(
        [property: JsonPropertyName("tag_name")] string? TagName,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("assets")] List<Asset>? Assets);

    private sealed record Asset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("browser_download_url")] Uri? Url);
}
