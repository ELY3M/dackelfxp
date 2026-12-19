using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DackelFxp.Ftp.Protocol;

/// <summary>The client certificate file cannot be used. Retrying does not help.</summary>
public sealed class FtpClientCertificateException : FtpException
{
    public FtpClientCertificateException(string message, bool passphraseProblem = false, Exception? inner = null) : base(message, inner)
    {
        PassphraseProblem = passphraseProblem;
    }

    /// <summary>The file is protected and the passphrase is missing or wrong.</summary>
    public bool PassphraseProblem { get; }
}

/// <summary>Result of checking a client certificate file without connecting.</summary>
/// <param name="NeedsPassphrase">Whether the file is protected; null if that could not be determined.</param>
/// <param name="Error">Why the file cannot be used; null if it can.</param>
public sealed record FtpClientCertificateCheck(bool? NeedsPassphrase, string? Error, string? Subject = null, DateTime? NotBefore = null, DateTime? NotAfter = null)
{
    public bool IsUsable => Error is null;
    public bool IsExpired => NotAfter < DateTime.Now;
    public bool IsNotYetValid => NotBefore > DateTime.Now;

    /// <summary>Opens the file and reports whether it needs a passphrase and whether the given one fits.</summary>
    public static FtpClientCertificateCheck Run(string path, string passphrase)
    {
        try
        {
            return Inspect(path, "", false);
        }
        catch (FtpClientCertificateException ex) when (!ex.PassphraseProblem)
        {
            return new(null, ex.Message);
        }
        catch (FtpClientCertificateException ex) when (passphrase.Length == 0)
        {
            return new(true, ex.Message);
        }
        catch (FtpClientCertificateException) { }

        try { return Inspect(path, passphrase, true); }
        catch (FtpClientCertificateException ex) { return new(true, ex.Message); }
    }

    private static FtpClientCertificateCheck Inspect(string path, string passphrase, bool needsPassphrase)
    {
        var all = FtpClientCertificate.Read(path, passphrase, forTls: false, out var certificate);
        try { return new(needsPassphrase, null, certificate.Subject, certificate.NotBefore, certificate.NotAfter); }
        finally { foreach (var c in all) c.Dispose(); }
    }
}

/// <summary>TLS client certificate with its private key, loaded from a PKCS#12 (.pfx/.p12) or PEM file.</summary>
internal sealed class FtpClientCertificate : IDisposable
{
    private const int ErrorInvalidPassword = unchecked((int)0x80070056);
    private readonly List<X509Certificate2> _certificates;

    private FtpClientCertificate(X509Certificate2 certificate, List<X509Certificate2> all)
    {
        _certificates = all;
        Certificate = certificate;
        var chain = new X509Certificate2Collection();
        foreach (var other in all.Where(c => c != certificate && c.Thumbprint != certificate.Thumbprint)) chain.Add(other);
        // offline: never fetch missing intermediates from URLs inside the certificate.
        Context = SslStreamCertificateContext.Create(certificate, chain, offline: true);
    }

    public X509Certificate2 Certificate { get; }
    public SslStreamCertificateContext Context { get; }

    public static FtpClientCertificate Load(string path, string passphrase)
    {
        var all = Read(path, passphrase, forTls: true, out var certificate);
        return new FtpClientCertificate(certificate, all);
    }

    /// <summary>Reads all certificates of the file; <paramref name="certificate"/> is the one with the private key.</summary>
    /// <param name="forTls">False = only look at the file: keys stay in memory and are not usable for TLS on Windows.</param>
    internal static List<X509Certificate2> Read(string path, string passphrase, bool forTls, out X509Certificate2 certificate)
    {
        var all = new List<X509Certificate2>();
        var encryptedPem = false;
        try
        {
            var data = File.ReadAllBytes(path);
            var pem = Encoding.Latin1.GetString(data);
            if (pem.Contains("-----BEGIN ", StringComparison.Ordinal))
            {
                encryptedPem = pem.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal);
                certificate = ReadPem(pem, passphrase, encryptedPem, forTls, all);
            }
            else
            {
                certificate = ReadPkcs12(data, passphrase, forTls, all);
            }
            return all;
        }
        catch (Exception ex)
        {
            foreach (var c in all) c.Dispose();
            throw ex switch
            {
                FtpClientCertificateException => ex,
                IOException or UnauthorizedAccessException => new FtpClientCertificateException(
                    Lang.T($"Client-Zertifikat nicht lesbar: {ex.Message}", $"Cannot read client certificate: {ex.Message}"), inner: ex),
                CryptographicException when encryptedPem || ex.HResult == ErrorInvalidPassword => passphrase.Length == 0
                    ? PassphraseMissing(ex)
                    : new FtpClientCertificateException(Lang.T("Die Passphrase des Client-Zertifikats ist falsch", "The passphrase of the client certificate is wrong"), true, ex),
                CryptographicException or ArgumentException or NotSupportedException => new FtpClientCertificateException(
                    Lang.T($"Client-Zertifikat ungültig: {ex.Message}", $"Invalid client certificate: {ex.Message}"), inner: ex),
                _ => ex,
            };
        }
    }

    private static X509Certificate2 ReadPkcs12(byte[] data, string passphrase, bool forTls, List<X509Certificate2> all)
    {
        // SChannel cannot use ephemeral keys (macOS does not support them at all). Stored keys are removed again on Dispose.
        var flags = forTls || OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
        all.AddRange(X509CertificateLoader.LoadPkcs12Collection(data, passphrase, flags));
        return all.FirstOrDefault(c => c.HasPrivateKey) ?? throw MissingKey();
    }

    private static X509Certificate2 ReadPem(string pem, string passphrase, bool encrypted, bool forTls, List<X509Certificate2> all)
    {
        if (!pem.Contains("PRIVATE KEY-----", StringComparison.Ordinal)) throw MissingKey();
        if (encrypted && passphrase.Length == 0) throw PassphraseMissing();

        var chain = new X509Certificate2Collection();
        chain.ImportFromPem(pem);
        all.AddRange(chain);

        var certificate = encrypted ? X509Certificate2.CreateFromEncryptedPem(pem, pem, passphrase) : X509Certificate2.CreateFromPem(pem, pem);
        if (forTls && OperatingSystem.IsWindows())
        {
            // SChannel needs a key from a key store, PEM import only gives an in-memory key.
            using var inMemory = certificate;
            certificate = X509CertificateLoader.LoadPkcs12(inMemory.Export(X509ContentType.Pkcs12), null);
        }
        all.Add(certificate);
        return certificate;
    }

    private static FtpClientCertificateException PassphraseMissing(Exception? inner = null) => new(
        Lang.T("Das Client-Zertifikat ist geschützt – bitte die Passphrase angeben", "The client certificate is protected – please enter its passphrase"), true, inner);

    private static FtpClientCertificateException MissingKey() => new(Lang.T(
        "Die Zertifikatsdatei enthält keinen privaten Schlüssel (nötig: .pfx/.p12 oder .pem mit Zertifikat und Schlüssel)",
        "The certificate file contains no private key (needed: .pfx/.p12 or .pem with certificate and key)"));

    public void Dispose()
    {
        foreach (var certificate in _certificates) certificate.Dispose();
    }
}
