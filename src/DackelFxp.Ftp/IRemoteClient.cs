using DackelFxp.Ftp.Listing;
using DackelFxp.Ftp.Protocol;
using DackelFxp.Ftp.Transfer;

namespace DackelFxp.Ftp;

/// <summary>
/// One connection to a remote site, independent of the protocol (FTP/FTPS or SFTP).
/// Implementations throw <see cref="FtpException"/> (or a subclass) for protocol and connection errors.
/// </summary>
public interface IRemoteClient : IAsyncDisposable
{
    event Action<FtpLogEntry>? Log;

    bool IsConnected { get; }
    DateTimeOffset LastActivity { get; }
    /// <summary>Directory the last listing was taken from (absolute).</summary>
    string WorkingDirectory { get; }

    Task ConnectAsync(CancellationToken ct = default);
    Task DisconnectAsync();
    /// <summary>Keeps an idle connection alive; returns false if it is busy.</summary>
    Task<bool> TryKeepAliveAsync(CancellationToken ct = default);

    Task<string> GetWorkingDirectoryAsync(CancellationToken ct = default);
    Task ChangeDirectoryAsync(string path, CancellationToken ct = default);
    Task<List<FtpListItem>> ListAsync(string? path = null, CancellationToken ct = default);

    Task MakeDirectoryAsync(string path, CancellationToken ct = default);
    /// <summary>Creates a directory; false if that failed (usually because it exists already).</summary>
    Task<bool> TryMakeDirectoryAsync(string path, CancellationToken ct = default);
    Task RemoveDirectoryAsync(string path, CancellationToken ct = default);
    Task DeleteFileAsync(string path, CancellationToken ct = default);
    Task RenameAsync(string from, string to, CancellationToken ct = default);
    /// <summary>Unix mode in octal, e.g. "755".</summary>
    Task SetPermissionsAsync(string path, string mode, CancellationToken ct = default);

    /// <summary>Returns the file size or -1 if the file does not exist or the server does not tell.</summary>
    Task<long> GetSizeAsync(string path, CancellationToken ct = default);
    /// <summary>Returns false if the server cannot set timestamps.</summary>
    Task<bool> SetModifiedTimeAsync(string path, DateTime time, CancellationToken ct = default);

    /// <summary>Downloads <paramref name="remotePath"/> into <paramref name="target"/>, starting at <paramref name="offset"/>.
    /// <paramref name="progress"/> reports the absolute position in the file.</summary>
    Task DownloadAsync(string remotePath, Stream target, long offset = 0, IProgress<long>? progress = null,
        BandwidthLimiter? limiter = null, CancellationToken ct = default);

    /// <summary>Uploads <paramref name="source"/> to <paramref name="remotePath"/>. With offset &gt; 0 the upload is
    /// resumed; a seekable source is positioned there, a non-seekable one must already start at the offset.</summary>
    Task UploadAsync(Stream source, string remotePath, long offset = 0, IProgress<long>? progress = null,
        BandwidthLimiter? limiter = null, CancellationToken ct = default);
}
