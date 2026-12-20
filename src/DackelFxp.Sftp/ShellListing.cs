using System.Globalization;
using System.Text.RegularExpressions;
using DackelFxp.Ftp.Listing;

namespace DackelFxp.Sftp;

/// <summary>Parses the output of "ls -lan [--full-time]" (GNU and BusyBox), taken with TZ=UTC0.</summary>
internal static partial class ShellListing
{
    // Device files have "major, minor" instead of a size.
    [GeneratedRegex(@"^(?<mode>[\-ldcbps][rwxsStT\-]{9})[+@.]?\s+\d+\s+(?<owner>\S+)\s+(?<group>\S+)\s+(?:(?<size>\d+)|\d+,\s*\d+)\s+(?:(?<full>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)(?:\.\d+)? [+\-]\d{4}|(?<mon>[A-Za-z]{3})\s+(?<day>\d{1,2})\s+(?<timeyear>\d{1,2}:\d\d|\d{4})) (?<name>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex LineRegex();

    public static FtpListItem? ParseLine(string line, DateTime utcNow)
    {
        var m = LineRegex().Match(line);
        if (!m.Success) return null;

        var mode = m.Groups["mode"].Value;
        var name = m.Groups["name"].Value;
        string? target = null;
        if (mode[0] == 'l' && name.IndexOf(" -> ", StringComparison.Ordinal) is >= 0 and var arrow)
        {
            target = name[(arrow + 4)..];
            name = name[..arrow];
        }

        return new FtpListItem
        {
            Name = name,
            Type = mode[0] switch { 'd' => FtpItemType.Directory, 'l' => FtpItemType.Link, _ => FtpItemType.File },
            Size = mode[0] != 'd' && long.TryParse(m.Groups["size"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : 0,
            Modified = ParseTime(m, utcNow),
            Permissions = mode,
            Owner = m.Groups["owner"].Value,
            Group = m.Groups["group"].Value,
            LinkTarget = target,
            RawLine = line,
        };
    }

    private static DateTime? ParseTime(Match m, DateTime utcNow)
    {
        if (m.Groups["full"].Success)
            return DateTime.TryParseExact(m.Groups["full"].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var local) ? local : null;

        var timeOrYear = m.Groups["timeyear"].Value;
        var date = FtpListParser.ParseUnixDate(m.Groups["mon"].Value, m.Groups["day"].Value, timeOrYear, utcNow);
        // Old entries only show the day; converting midnight UTC would move some of them to the day before.
        return timeOrYear.Contains(':') && date is { } utc ? DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime() : date;
    }
}
