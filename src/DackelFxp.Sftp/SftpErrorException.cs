using DackelFxp.Ftp.Protocol;

namespace DackelFxp.Sftp;

/// <summary>An SFTP request failed. <see cref="IsPermanent"/>: retrying the same request will not help
/// (missing file, permission denied, unusable key file).</summary>
public sealed class SftpErrorException(string message, bool isPermanent, Exception? inner = null) : FtpException(message, inner)
{
    public bool IsPermanent { get; } = isPermanent;
}
