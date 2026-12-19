using DackelFxp.Ftp;
using DackelFxp.Ftp.Listing;
using DackelFxp.Ftp.Protocol;
using DackelFxp.Sftp;

namespace DackelFxp.Core.Browsing;

public sealed record RecursiveListingEntry(string Path, bool IsDirectory, long Size, DateTime? Modified)
{
    public bool HasSafePath => Path.StartsWith('/') && Path.Length > 1 && Path[1..].Split('/').All(EntryName.IsSafeRemote);
}

public sealed record RecursiveListingResult(IReadOnlyList<RecursiveListingEntry> Entries, bool IsPartial);

internal static class RecursiveListing
{
    private const int MaxEntries = 100_000;
    private const int MaxDirectories = 10_000;

    public static bool IsSafePath(string path) => path == "/" || path.StartsWith('/') &&
        path[1..].Split('/').All(EntryName.IsSafeRemote);

    public static async Task<RecursiveListingResult> ScanAsync(IRemoteClient client, string path, CancellationToken ct)
    {
        await client.ChangeDirectoryAsync(path, ct).ConfigureAwait(false);
        var root = client.WorkingDirectory.TrimEnd('/');
        if (root.Length == 0) root = "/";
        if (!IsSafePath(root)) throw new UnsafeEntryNameException(root);

        var results = new List<RecursiveListingEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { root };
        var pending = new Stack<string>();
        pending.Push(root);
        var partial = false;
        var directories = 0;
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            if (directories++ == MaxDirectories) return new(results, true);

            List<FtpListItem> entries;
            try
            {
                entries = client is FtpClient ftp
                    ? await ftp.ListIncludingHiddenAsync(directory, ct).ConfigureAwait(false)
                    : await client.ListAsync(directory, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (directory != root && ex is (UnauthorizedAccessException or FileNotFoundException
                                               or FtpCommandException { Reply.Code: 550 }
                                               or SftpErrorException { IsPermanent: true, IsLoginFailure: false }))
            {
                partial = true;
                continue;
            }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Name is "." or ".." || entry.Type == FtpItemType.Link) continue;
                if (!EntryName.IsSafeRemote(entry.Name)) { partial = true; continue; }
                var child = FtpPath.Combine(directory, entry.Name);
                if (!seen.Add(child)) continue;
                if (results.Count == MaxEntries) return new(results, true);
                results.Add(new(child, entry.IsDirectory, entry.Size, entry.Modified));
                if (entry.IsDirectory) pending.Push(child);
            }
        }
        return new(results, partial);
    }
}
