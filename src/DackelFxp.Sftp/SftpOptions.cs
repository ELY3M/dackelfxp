using System.Text;

namespace DackelFxp.Sftp;

/// <summary>The host key a server presented during the SSH handshake.</summary>
/// <param name="Algorithm">e.g. "ssh-ed25519".</param>
/// <param name="Fingerprint">SHA-256 fingerprint, base64 without padding (like OpenSSH prints it after "SHA256:").</param>
/// <param name="KeyLength">Key size in bits.</param>
public sealed record SshHostKey(string Algorithm, string Fingerprint, int KeyLength)
{
    /// <summary>"ssh-ed25519 SHA256:..." – the form stored with a site.</summary>
    public string Id => $"{Algorithm} SHA256:{Fingerprint}";
}

/// <summary>Decides whether the presented host key is trusted. Called during the handshake (may block).</summary>
public delegate bool SshHostKeyValidator(SshHostKey key);

public sealed class SftpOptions
{
    public required string Host { get; init; }
    public int Port { get; init; } = 22;
    public string User { get; init; } = "";
    /// <summary>Used for "password" and "keyboard-interactive" authentication. Empty = not offered.</summary>
    public string Password { get; init; } = "";
    /// <summary>Private key file (OpenSSH, PKCS#1/#8 or PuTTY format). Empty = no key authentication.</summary>
    public string PrivateKeyPath { get; init; } = "";
    public string PrivateKeyPassphrase { get; init; } = "";

    /// <summary>Required: without a validator every host key is rejected.</summary>
    public SshHostKeyValidator? HostKeyValidator { get; init; }

    /// <summary>File name encoding. Null = UTF-8 (the SFTP default).</summary>
    public Encoding? Encoding { get; init; }

    /// <summary>Use shell commands right away: the server is already known to have no SFTP.</summary>
    public bool SkipSftp { get; init; }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>Maximum wait for a single SFTP request (listing, open, read block, ...).</summary>
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(60);
}
