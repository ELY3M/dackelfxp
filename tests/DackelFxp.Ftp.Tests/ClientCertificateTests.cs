using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DackelFxp.Ftp.Protocol;

namespace DackelFxp.Ftp.Tests;

public sealed class ClientCertificateTests : IDisposable
{
    private const string Passphrase = "cert-pass";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateTempSubdirectory("dackel-cert").FullName;
    private readonly RSA _key = RSA.Create(2048);
    private readonly X509Certificate2 _certificate;

    public ClientCertificateTests()
    {
        var request = new CertificateRequest("CN=dackel-client", _key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        _certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
    }

    public void Dispose()
    {
        _certificate.Dispose();
        _key.Dispose();
        Directory.Delete(_root, true);
    }

    private string Write(string format)
    {
        var path = Path.Combine(_root, format);
        switch (format)
        {
            case "protected.pfx": File.WriteAllBytes(path, _certificate.Export(X509ContentType.Pkcs12, Passphrase)); break;
            case "plain.pfx": File.WriteAllBytes(path, _certificate.Export(X509ContentType.Pkcs12)); break;
            case "plain.pem": File.WriteAllText(path, _certificate.ExportCertificatePem() + "\n" + _key.ExportPkcs8PrivateKeyPem()); break;
            case "protected.pem":
                var pbe = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10_000);
                File.WriteAllText(path, _key.ExportEncryptedPkcs8PrivateKeyPem(Passphrase, pbe) + "\n" + _certificate.ExportCertificatePem());
                break;
            case "nokey.pem": File.WriteAllText(path, _certificate.ExportCertificatePem()); break;
            case "garbage.pfx": File.WriteAllText(path, "not a certificate"); break;
        }
        return path;
    }

    private static FtpClient Client(FakeFtpServer server, string path, string passphrase) => new(new FtpOptions
    {
        Host = "127.0.0.1", Port = server.Port, User = "test", Password = "secret",
        TlsMode = server.ImplicitTls ? FtpTlsMode.Implicit : FtpTlsMode.Explicit,
        ClientCertificatePath = path, ClientCertificatePassphrase = passphrase,
        CertificateValidator = (_, _, _) => true,
        ReadTimeout = TimeSpan.FromSeconds(10), DataTimeout = TimeSpan.FromSeconds(10),
    });

    [Theory]
    [InlineData("protected.pfx", Passphrase, false)]
    [InlineData("plain.pfx", "", false)]
    [InlineData("plain.pem", "", false)]
    [InlineData("protected.pem", Passphrase, false)]
    [InlineData("protected.pfx", Passphrase, true)]
    public async Task Certificate_Is_Sent_On_Control_And_Data_Connections(string format, string passphrase, bool implicitTls)
    {
        await using var server = new FakeFtpServer(tls: true, implicitTls: implicitTls) { RequireClientCertificate = true };
        server.Files["/f.bin"] = [1, 2, 3];
        await using var client = Client(server, Write(format), passphrase);
        await client.ConnectAsync(Ct);
        using var target = new MemoryStream();
        await client.DownloadAsync("/f.bin", target, ct: Ct);

        Assert.Equal([1, 2, 3], target.ToArray());
        Assert.NotEmpty(server.ClientCertificates);
        Assert.All(server.ClientCertificates, thumbprint => Assert.Equal(_certificate.Thumbprint, thumbprint));
    }

    [Theory]
    [InlineData("protected.pfx", "", true, false)]
    [InlineData("protected.pfx", "wrong", true, false)]
    [InlineData("protected.pfx", Passphrase, true, true)]
    [InlineData("protected.pem", "", true, false)]
    [InlineData("protected.pem", "wrong", true, false)]
    [InlineData("protected.pem", Passphrase, true, true)]
    [InlineData("plain.pfx", "", false, true)]
    [InlineData("plain.pfx", "not needed", false, true)]
    [InlineData("plain.pem", "", false, true)]
    [InlineData("nokey.pem", "", null, false)]
    [InlineData("garbage.pfx", "", null, false)]
    [InlineData("missing.pfx", "", null, false)]
    public void Check_Reports_Whether_A_Passphrase_Is_Needed_And_Fits(string format, string passphrase, bool? needsPassphrase, bool usable)
    {
        var check = FtpClientCertificateCheck.Run(Write(format), passphrase);
        Assert.Equal((needsPassphrase, usable), (check.NeedsPassphrase, check.IsUsable));
        if (usable) Assert.Equal(("CN=dackel-client", false, false), (check.Subject, check.IsExpired, check.IsNotYetValid));
    }

    [Fact]
    public async Task Server_That_Requires_A_Certificate_Rejects_Clients_Without_One()
    {
        await using var server = new FakeFtpServer(tls: true) { RequireClientCertificate = true };
        await using var client = Client(server, "", "");
        await Assert.ThrowsAnyAsync<FtpException>(() => client.ConnectAsync(Ct));
    }

    [Theory]
    [InlineData("protected.pfx", "wrong")]
    [InlineData("protected.pem", "wrong")]
    [InlineData("protected.pem", "")]
    [InlineData("nokey.pem", "")]
    [InlineData("garbage.pfx", "")]
    [InlineData("missing.pfx", "")]
    public async Task Unusable_File_Is_Reported_Before_Connecting(string format, string passphrase)
    {
        await using var server = new FakeFtpServer(tls: true);
        await using var client = Client(server, Write(format), passphrase);
        await Assert.ThrowsAsync<FtpClientCertificateException>(() => client.ConnectAsync(Ct));
        Assert.Empty(server.ReceivedCommands);
    }
}
