using System.Text.Json.Serialization;
using DackelFxp.Ftp;
using DackelFxp.Ftp.Transfer;

namespace DackelFxp.Core.Sites;

public enum TlsVersion { Auto, Tls12, Tls13 }

public enum SiteProtocol { Ftp, Sftp }

/// <summary>How to log in: with the stored password, asking for it on connect, or anonymously.</summary>
public enum SiteLoginType { Password, AskPassword, Anonymous }

public sealed class Bookmark
{
    public string Name { get; set; } = "";
    public string RemotePath { get; set; } = "/";
    public string? LocalPath { get; set; }
}

/// <summary>A saved server entry in the site manager.</summary>
public sealed class Site
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = Lang.T("Neue Site", "New site");
    /// <summary>Folder path in the site tree, e.g. "Scene/EU". Empty = root.</summary>
    public string Group { get; set; } = "";

    public SiteProtocol Protocol { get; set; } = SiteProtocol.Ftp;
    [JsonIgnore] public bool IsSftp => Protocol == SiteProtocol.Sftp;

    public string Host { get; set; } = "";
    public int Port { get; set; } = 21;
    public SiteLoginType LoginType { get; set; } = SiteLoginType.Password;
    public string User { get; set; } = "";
    /// <summary>Encrypted with <see cref="Infrastructure.SecretProtector"/>; plain text only in memory.</summary>
    public string ProtectedPassword { get; set; } = "";
    [JsonIgnore] public string Password { get; set; } = "";
    /// <summary>User name and password to send, also for anonymous logins.</summary>
    [JsonIgnore] public string LoginUser => LoginType == SiteLoginType.Anonymous ? "anonymous" : User;
    [JsonIgnore] public string LoginPassword => LoginType == SiteLoginType.Anonymous ? "anonymous@" : Password;

    /// <summary>SFTP: private key file (OpenSSH, PKCS#8 or PuTTY). Empty = password only.</summary>
    public string PrivateKeyPath { get; set; } = "";
    /// <summary>Encrypted like the password; plain text only in memory.</summary>
    public string ProtectedKeyPassphrase { get; set; } = "";
    [JsonIgnore] public string KeyPassphrase { get; set; } = "";
    /// <summary>SFTP: host key the user accepted permanently, e.g. "ssh-ed25519 SHA256:...".</summary>
    public string? TrustedHostKey { get; set; }

    public FtpTlsMode TlsMode { get; set; } = FtpTlsMode.Explicit;
    public bool ProtectData { get; set; } = true;
    public TlsVersion TlsVersion { get; set; } = TlsVersion.Auto;
    public bool ClearControlChannel { get; set; }
    /// <summary>SHA-256 fingerprint of a certificate the user accepted permanently.</summary>
    public string? TrustedCertificate { get; set; }
    /// <summary>FTPS: client certificate with private key (.pfx/.p12 or PEM). Empty = none.</summary>
    public string ClientCertificatePath { get; set; } = "";
    /// <summary>Encrypted like the password; plain text only in memory.</summary>
    public string ProtectedClientCertificatePassphrase { get; set; } = "";
    [JsonIgnore] public string ClientCertificatePassphrase { get; set; } = "";

    public FtpDataMode DataMode { get; set; } = FtpDataMode.Passive;
    public bool PassiveUseControlHost { get; set; } = true;
    public FtpListMethod ListMethod { get; set; } = FtpListMethod.Auto;
    public FtpPretMode PretMode { get; set; } = FtpPretMode.Auto;
    /// <summary>"auto", "utf-8", "iso-8859-1", ...</summary>
    public string Encoding { get; set; } = "auto";
    public double TimeZoneOffsetHours { get; set; }

    /// <summary>Never use direct FXP with this site; site-to-site transfers run through this client.</summary>
    public bool DisableFxp { get; set; }
    [JsonIgnore] public bool SupportsFxp => !IsSftp && !DisableFxp;
    public FxpSecureMode FxpSecureMode { get; set; } = FxpSecureMode.Auto;
    public bool FxpAllowClear { get; set; }
    public FxpPassiveSide FxpPassiveSide { get; set; } = FxpPassiveSide.Auto;

    public int MaxConnections { get; set; } = 2;
    public int KeepAliveSeconds { get; set; } = 60;
    public int RetryCount { get; set; } = 3;
    public int RetryDelaySeconds { get; set; } = 10;
    /// <summary>KB/s, 0 = unlimited.</summary>
    public int DownloadLimitKb { get; set; }
    /// <summary>KB/s, 0 = unlimited.</summary>
    public int UploadLimitKb { get; set; }
    /// <summary>Only read from files of version 1.2 and older, which had one limit for both directions.</summary>
    public int SpeedLimitKb { set => DownloadLimitKb = UploadLimitKb = value; }
    /// <summary>FTP: raw commands sent after every login, one per line.</summary>
    public string LoginCommands { get; set; } = "";

    public string RemotePath { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public string? SkipListName { get; set; }
    public List<Bookmark> Bookmarks { get; set; } = [];
    public string Notes { get; set; } = "";

    public DateTimeOffset? LastConnected { get; set; }

    /// <summary>Site that only lives for this session (quick connect).</summary>
    [JsonIgnore] public bool IsTemporary { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"{Host}:{Port}" : Name;

    public Site Clone()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(this, Infrastructure.Json.Options);
        var copy = System.Text.Json.JsonSerializer.Deserialize<Site>(json, Infrastructure.Json.Options)!;
        copy.Password = Password;
        copy.KeyPassphrase = KeyPassphrase;
        copy.ClientCertificatePassphrase = ClientCertificatePassphrase;
        copy.IsTemporary = IsTemporary;
        return copy;
    }
}
