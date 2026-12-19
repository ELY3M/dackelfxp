using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using DackelFxp.Ftp;

namespace DackelFxp.Core.Sites;

public sealed record FlashFxpPreview(IReadOnlyList<Site> Sites, int Invalid, bool IsSiteFile);

public static class FlashFxpImport
{
    private const int MaxLength = 8 * 1024 * 1024;

    public static FlashFxpPreview Read(string path)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxLength) throw InvalidFile();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        string? utf8 = null;
        try { utf8 = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { }
        if (utf8?.StartsWith("[UTF8/MIXED]", StringComparison.OrdinalIgnoreCase) == true)
            return ReadSiteFile(utf8);

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxLength,
        };
        // FlashFXP 5 can write UTF-8 bytes with a windows-1252 declaration.
        using var reader = utf8 is null ? XmlReader.Create(new MemoryStream(bytes), settings)
            : XmlReader.Create(new StringReader(utf8), settings);
        var root = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
        if (root is null || !(Is(root, "SITES") || Is(root, "GROUP") || Is(root, "SITE")))
            throw new InvalidDataException(Lang.T("Keine FlashFXP-Site-Datei.", "This file is not a FlashFXP site export."));
        if (root.Descendants().Any(element => Is(element, "ENCRYPTEDDATA") ||
            (Is(element, "PASSWORD") || Is(element, "PASS")) && (element.HasElements || element.HasAttributes)))
            throw new InvalidDataException(Lang.T("Nicht unterstütztes Passwortformat im FlashFXP-Export.",
                "Unsupported password format in the FlashFXP export."));

        var sites = new List<Site>();
        var pending = new Stack<(XElement Element, string Group)>();
        var invalid = 0;
        pending.Push((root, ""));
        while (pending.TryPop(out var node))
        {
            var (element, group) = node;
            if (Is(element, "SITE"))
            {
                var site = ReadSite(element, group);
                if (site is null) invalid++;
                else sites.Add(site);
                continue;
            }

            if (Is(element, "GROUP") && Value(element, "NAME") is { } groupName)
            {
                group = JoinGroup(group, groupName);
            }

            foreach (var child in element.Elements().Reverse())
                if (Is(child, "SITE") || Is(child, "GROUP") || Is(child, "SITES"))
                    pending.Push((child, group));
        }
        return new(sites, invalid, false);
    }

    private static FlashFxpPreview ReadSiteFile(string text)
    {
        var sites = new List<Site>();
        var invalid = 0;
        string? name = null;
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var lines = new StringReader(text);
        lines.ReadLine(); // [UTF8/MIXED]
        while (lines.ReadLine() is { } line)
        {
            if (line.Length > 1 && line[0] == '[' && line[^1] == ']')
            {
                AddSite();
                fields.Clear();
                name = line[1..^1];
            }
            else if (name is not null && line.IndexOf('=') is > 0 and var equals)
                fields.TryAdd(line[..equals], line[(equals + 1)..]);
        }
        AddSite();
        return new(sites, invalid, true);

        void AddSite()
        {
            if (name is null) return;
            var parts = name.Split("\u001E ", StringSplitOptions.None);
            var group = string.Join('/', parts[..^1].Select(part => FolderSegment(part.TrimStart('\u007F'))));
            var options = fields.GetValueOrDefault("options");
            string? Field(string key) => fields.GetValueOrDefault(key);
            var element = new XElement("SITE", new XAttribute("NAME", parts[^1]),
                new XElement("ADDRESS", Field("IP")), new XElement("PORT", Field("port")),
                new XElement("USER", Field("user")), new XElement("OPTIONS", options),
                new XElement("LOGIN_TYPE", Field("LoginType")),
                new XElement("LOCALPATH", Field("localpath")), new XElement("REMOTEPATH", Field("path")),
                new XElement("NOTES", Field("notes")?.Replace('\u0001', '\n')));
            var site = ReadSite(element, group);
            if (site is null) { invalid++; return; }

            // Native site files require credential entry after import. XML exports can contain plain passwords.
            if (site.LoginType == SiteLoginType.Password) site.LoginType = SiteLoginType.AskPassword;
            site.RetryCount = Number(Field("retry"), site.RetryCount, 100);
            site.RetryDelaySeconds = Number(Field("delay"), site.RetryDelaySeconds, 3600);
            if (Option(options, 33) == '1') site.DownloadLimitKb = Number(Field("DSL"), 0);
            if (Option(options, 32) == '1') site.UploadLimitKb = Number(Field("USL"), 0);
            if (!site.IsSftp)
            {
                site.Encoding = EncodingName(Field("CP"));
                site.LoginCommands = Field("cmd")?.Replace('\u0001', '\n') ?? "";
            }
            sites.Add(site);
        }
    }

    private static InvalidDataException InvalidFile() => new(Lang.T("Ungültige oder zu große FlashFXP-Site-Datei.",
        "Invalid or oversized FlashFXP site file."));

    /// <summary>Name as used by the site manager; "auto" if .NET does not know the encoding.</summary>
    private static string EncodingName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "auto";
        try
        {
            Encoding.GetEncoding(name.Trim());
            return name.Trim().ToLowerInvariant();
        }
        catch (ArgumentException) { return "auto"; }
    }

    private static char Option(string? options, int index) => options?.Length > index ? options[index] : '\0';

    private static int Number(string? value, int fallback, int max = int.MaxValue) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number <= max ? number : fallback;

    private static Site? ReadSite(XElement element, string group)
    {
        var host = Value(element, "ADDRESS", "HOST")?.Trim();
        if (string.IsNullOrEmpty(host) || host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@'))
            return null;
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        if (host.Length == 0) return null;

        var protocol = Value(element, "PROTOCOL")?.Trim().ToUpperInvariant();
        if (protocol is not (null or "" or "FTP" or "FTPS" or "FTPES" or "SFTP")) return null;
        var options = Value(element, "OPTIONS");
        var sftp = protocol == "SFTP" || string.IsNullOrEmpty(protocol) && Option(options, 38) == '1';
        var tls = GetTlsMode(sftp ? "SFTP" : protocol, Value(element, "SSL"), options);
        if (tls is null) return null;
        var port = sftp ? 22 : tls == FtpTlsMode.Implicit ? 990 : 21;
        if (Value(element, "PORT") is { Length: > 0 } rawPort &&
            (!int.TryParse(rawPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
            return null;

        var user = Value(element, "USERNAME", "USER");
        var site = new Site
        {
            Name = Value(element, "NAME") is { Length: > 0 } name ? name : host,
            Group = JoinGroup(group, Value(element, "GROUP") ?? ""),
            Host = host,
            Port = port,
            LoginType = Value(element, "LOGIN_TYPE") switch
            {
                "0" => SiteLoginType.Anonymous,
                "2" => SiteLoginType.AskPassword,
                _ => SiteLoginType.Password,
            },
            User = string.IsNullOrEmpty(user) ? "anonymous" : user,
            Password = Value(element, "PASSWORD", "PASS") ?? "",
            Protocol = sftp ? SiteProtocol.Sftp : SiteProtocol.Ftp,
            TlsMode = tls.Value,
            DataMode = Value(element, "PASSIVE")?.Trim().ToUpperInvariant() is "0" or "FALSE" or "NO" or "ACTIVE" or "OFF"
                || Option(options, 0) == '1' ? FtpDataMode.Active : FtpDataMode.Passive,
            ProtectData = Option(options, 15) != '0' || Option(options, 16) != '0',
            ClearControlChannel = !sftp && Option(options, 34) == '1',
            PassiveUseControlHost = Option(options, 48) != '1',
            DisableFxp = Option(options, 47) == '1',
            KeepAliveSeconds = Option(options, 4) == '1' ? 0 : 60,
            ListMethod = Option(options, 42) switch
            {
                '1' => FtpListMethod.List, '2' => FtpListMethod.Mlsd, '3' => FtpListMethod.StatL, _ => FtpListMethod.Auto,
            },
            LocalPath = Value(element, "LOCALPATH", "LPATH") ?? "",
            RemotePath = Value(element, "REMOTEPATH", "RPATH") ?? "",
            // The export indents the CDATA section.
            Notes = Value(element, "NOTES", "REMARK")?.Trim() ?? "",
        };
        foreach (var bookmark in element.Elements().Where(child => Is(child, "BOOKMARK")))
            if (Value(bookmark, "REMOTE") is { Length: > 0 } remote)
                site.Bookmarks.Add(new Bookmark { Name = Value(bookmark, "CAPTION", "NAME") ?? remote,
                    RemotePath = remote, LocalPath = Value(bookmark, "LOCAL") });
        return site;
    }

    private static FtpTlsMode? GetTlsMode(string? protocol, string? ssl, string? options) => protocol switch
    {
        "SFTP" => FtpTlsMode.None,
        "FTPS" => FtpTlsMode.Implicit,
        "FTPES" => FtpTlsMode.Explicit,
        _ => ssl?.Trim().ToUpperInvariant() switch
        {
            "NONE" => FtpTlsMode.None,
            "IMPLICIT SSL" => FtpTlsMode.Implicit,
            "AUTH SSL" or "AUTH TLS" => FtpTlsMode.Explicit,
            // Some older exports omit SSL but include proprietary connection options.
            // Require TLS when those exports leave the intended security mode unclear.
            null or "" => Option(options, 14) switch
            {
                '0' => FtpTlsMode.None, '1' => FtpTlsMode.Implicit, '2' or '3' => FtpTlsMode.Explicit,
                _ => string.IsNullOrWhiteSpace(options) ? FtpTlsMode.None : FtpTlsMode.Explicit,
            },
            _ => null,
        },
    };

    private static string JoinGroup(string parent, string child)
    {
        if (parent.Length + child.Length > 4096)
            throw new InvalidDataException(Lang.T("Ein FlashFXP-Gruppenpfad ist zu lang.", "A FlashFXP group path is too long."));
        var path = string.Join('/', child.Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(FolderSegment));
        var combined = parent.Length == 0 ? path : path.Length == 0 ? parent : $"{parent}/{path}";
        if (combined.Count(c => c == '/') >= 128)
            throw new InvalidDataException(Lang.T("Zu viele verschachtelte FlashFXP-Gruppen.", "FlashFXP groups are nested too deeply."));
        return combined;
    }

    private static string FolderSegment(string value) => value.Replace('/', '／').Replace('\\', '＼');

    private static bool Is(XElement element, string name) =>
        element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static string? Value(XElement element, params string[] names)
    {
        foreach (var name in names)
        {
            var attribute = element.Attributes().FirstOrDefault(attribute =>
                attribute.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (attribute is not null) return attribute.Value;
            var child = element.Elements().FirstOrDefault(child => Is(child, name) && !child.HasElements);
            if (child is not null) return child.Value;
        }
        return null;
    }
}
