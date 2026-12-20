using System.Globalization;
using System.Net.Sockets;
using System.Text;
using DackelFxp.Ftp;
using DackelFxp.Ftp.Listing;
using DackelFxp.Ftp.Transfer;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace DackelFxp.Sftp;

/// <summary>
/// File access through shell commands for SSH servers without SFTP (e.g. Dropbear on cameras and routers),
/// the same idea as the SCP mode of other clients. The data runs through cat/dd instead of the scp program:
/// that allows resuming, does not need the size in advance and works without scp on the server.
/// Needs a POSIX shell and the usual tools; BusyBox is enough. Every command runs in its own channel.
/// All paths must be absolute. Not thread-safe, the owner serializes the calls.
/// </summary>
internal sealed class ShellSession(SshClient ssh, Encoding encoding, TimeSpan timeout) : IDisposable
{
    private const string Marker = "dackelfxp";
    /// <summary>UTC times, and English messages without mangling names: with plain "C" BusyBox prints '?' for umlauts.</summary>
    private const string Prologue = "export LC_ALL=C.UTF-8 TZ=UTC0 2>/dev/null; ";
    private const int BlockSize = 64 * 1024;
    /// <summary>SSH.NET buffers everything a command prints in memory, no matter how slowly it is read.
    /// Larger files are therefore fetched in pieces of this size.</summary>
    internal const int MaxChunk = 8 * 1024 * 1024;

    private bool _fullTime;

    public bool IsConnected => ssh.IsConnected;

    /// <summary>Checks that the shell is usable and returns the home directory.</summary>
    public async Task<string> InitializeAsync(CancellationToken ct)
    {
        var (_, output, error) = await ExecuteAsync(
            $"echo {Marker}; pwd -P; ls -land --full-time / >/dev/null 2>&1 && echo full-time", ct).ConfigureAwait(false);
        var lines = output.Split('\n');
        // Text printed by a login script would end up in every downloaded file, so it is refused as well.
        if (lines.Length < 2 || lines[0] != Marker || !lines[1].StartsWith('/'))
        {
            var reply = LastLine(error) is { Length: > 0 } message ? message : lines[0];
            throw new SftpErrorException(Lang.T(
                $"Anmeldung erfolgreich, aber der Server bietet weder SFTP noch eine nutzbare Shell: {reply}",
                $"Login succeeded, but the server offers neither SFTP nor a usable shell: {reply}"), true);
        }
        _fullTime = lines.Contains("full-time");
        return lines[1];
    }

    public Task PingAsync(CancellationToken ct) => ExecuteAsync(":", ct);

    /// <summary>Lists a directory and returns its real path (links and ".." resolved).</summary>
    public async Task<(string Path, List<FtpListItem> Items)> ListAsync(string path, CancellationToken ct)
    {
        var (status, output, error) = await ExecuteAsync(
            $"cd -P {Quote(path)} && pwd -P && ls -lan{(_fullTime ? " --full-time" : "")}", ct).ConfigureAwait(false);
        var lines = output.Split('\n');
        var now = DateTime.UtcNow;
        var entries = lines.Skip(1).Select(line => ShellListing.ParseLine(line, now)).OfType<FtpListItem>().ToList();
        // ls also fails if only some entries are unreadable. A readable directory always contains ".".
        if (entries.Count == 0)
            throw status == 0
                ? new SftpErrorException(Lang.T("'LIST': unbekanntes Format der ls-Ausgabe", "'LIST': unknown ls output format"), true)
                : Failure("LIST", error);
        return (lines[0], entries.Where(i => i.Name is not ("." or "..")).ToList());
    }

    public async Task<string> ResolveDirectoryAsync(string path, CancellationToken ct) =>
        (await RunAsync("CD", $"cd -P {Quote(path)} && pwd -P", ct).ConfigureAwait(false)).TrimEnd('\n');

    /// <summary>Attributes of a file or directory (links followed); null if it does not exist.</summary>
    public async Task<FtpListItem?> StatAsync(string path, CancellationToken ct)
    {
        var (status, output, error) = await ExecuteAsync($"ls -lnLd {Quote(path)}", ct).ConfigureAwait(false);
        if (status == 0 && ShellListing.ParseLine(output.Split('\n')[0], DateTime.UtcNow) is { } item) return item;
        return IsNotFound(error) ? null : throw Failure("SIZE", error);
    }

    public Task MakeDirectoryAsync(string path, CancellationToken ct) => RunAsync("MKDIR", $"mkdir {Quote(path)}", ct);

    public Task RemoveDirectoryAsync(string path, CancellationToken ct) => RunAsync("RMDIR", $"rmdir {Quote(path)}", ct);

    public Task DeleteFileAsync(string path, CancellationToken ct) => RunAsync("RM", $"rm {Quote(path)} </dev/null", ct);

    public Task RenameAsync(string from, string to, CancellationToken ct)
    {
        // Like SFTP: never replace an existing file; mv would also move into an existing directory.
        var target = Quote(to);
        return RunAsync("RENAME",
            $"if [ -e {target} ] || [ -L {target} ]; then echo 'File exists' >&2; exit 1; fi; mv {Quote(from)} {target} </dev/null", ct);
    }

    public Task SetPermissionsAsync(string path, string mode, CancellationToken ct) =>
        RunAsync("CHMOD", $"chmod {mode} {Quote(path)}", ct);

    public Task SetModifiedTimeAsync(string path, DateTime time, CancellationToken ct)
    {
        var utc = time.ToUniversalTime();
        var posix = utc.ToString("yyyyMMddHHmm.ss", CultureInfo.InvariantCulture);
        var text = utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        // Old BusyBox versions only know -d.
        return RunAsync("SETSTAT", $"touch -c -t {posix} {Quote(path)} 2>/dev/null || touch -c -d '{text}' {Quote(path)}", ct);
    }

    // ---------------------------------------------------------------- transfers

    public async Task DownloadAsync(string path, Stream target, long offset, Func<int, CancellationToken, ValueTask> onBlock,
        BandwidthLimiter? limiter, CancellationToken ct)
    {
        var file = await StatAsync(path, ct).ConfigureAwait(false) ?? throw Failure("GET", "No such file");
        if (!file.Permissions!.StartsWith('-'))
            throw new SftpErrorException(Lang.T("'GET': keine normale Datei", "'GET': not a regular file"), true);

        var position = offset;
        while (true)
        {
            var chunk = ChunkSize(limiter);
            var isLast = file.Size - position <= chunk;
            // dd can only skip whole blocks; the start of the first one is dropped here.
            var skip = (int)(position % BlockSize);
            var wholeFile = isLast && position == 0;
            var command = wholeFile
                ? $"cat {Quote(path)}" // also right for /proc and /sys, where the listed size is wrong
                : $"dd if={Quote(path)} bs={BlockSize} skip={position / BlockSize}{(isLast ? "" : $" count={chunk / BlockSize}")}";
            var received = await ReceiveAsync(command, target, skip, onBlock, ct).ConfigureAwait(false);
            position += received;
            if (isLast ? !wholeFile && position < file.Size : received != chunk - skip)
                throw new SftpErrorException(Lang.T("'GET': Datei wurde während der Übertragung kürzer", "'GET': file became shorter during the transfer"), false);
            if (isLast) return;
        }
    }

    /// <summary>With a speed limit about one second per piece, otherwise the limit would only hold on average.</summary>
    internal static int ChunkSize(BandwidthLimiter? limiter)
    {
        long size = MaxChunk;
        for (; limiter is not null; limiter = limiter.Parent)
            if (limiter.BytesPerSecond > 0) size = Math.Min(size, limiter.BytesPerSecond);
        return (int)Math.Max(1, size / BlockSize) * BlockSize;
    }

    /// <summary>Copies the output of a command to <paramref name="target"/> without the first <paramref name="skip"/> bytes.</summary>
    private async Task<long> ReceiveAsync(string script, Stream target, int skip, Func<int, CancellationToken, ValueTask> onBlock, CancellationToken ct)
    {
        using var command = ssh.CreateCommand(Prologue + script, encoding);
        command.CommandTimeout = Timeout.InfiniteTimeSpan;
        var execution = command.ExecuteAsync(CancellationToken.None);
        Observe(execution);
        var buffer = new byte[BlockSize];
        long total = 0;
        while (true)
        {
            // Reads of SSH.NET block and ignore the token. After an abort the pending one ends with the command.
            var read = Task.Run(() => command.OutputStream.Read(buffer, 0, buffer.Length), CancellationToken.None);
            Observe(read);
            var count = await read.WaitAsync(timeout, ct).ConfigureAwait(false);
            if (count == 0) break;
            var dropped = Math.Min(skip, count);
            skip -= dropped;
            if (count == dropped) continue;
            await onBlock(count - dropped, ct).ConfigureAwait(false);
            await target.WriteAsync(buffer.AsMemory(dropped, count - dropped), ct).ConfigureAwait(false);
            total += count - dropped;
        }
        await execution.WaitAsync(timeout, ct).ConfigureAwait(false);
        if (command.ExitStatus != 0) throw Failure("GET", command.Error);
        return total;
    }

    public async Task UploadAsync(Stream source, string path, long offset, Func<int, CancellationToken, ValueTask> onBlock, CancellationToken ct)
    {
        if (offset > 0)
        {
            // The data is appended, so the file must end exactly where the transfer continues.
            var size = (await StatAsync(path, ct).ConfigureAwait(false))?.Size ?? 0;
            if (size != offset)
                throw new SftpErrorException(Lang.T(
                    $"'PUT': Fortsetzen nicht möglich, die Datei hat {size} statt {offset} Bytes",
                    $"'PUT': cannot resume, the file has {size} instead of {offset} bytes"), false);
            if (source.CanSeek) source.Seek(offset, SeekOrigin.Begin);
        }

        // The first output byte tells whether the file could be opened, before any data is sent. After an error the
        // shell has to keep reading until the input ends: SSH.NET hangs (or loses the session) when it writes to a
        // command that has already ended, and Dropbear does not report the end while the input is open.
        // SSH.NET also never sends the end of an input without any data (empty file, failed open), hence the
        // empty line at the start, which "read" consumes.
        var script = $"read -r start; {{ echo ready >&3; cat || {{ cat >/dev/null; exit 1; }}; }} 3>&1 {(offset > 0 ? ">>" : ">")}{Quote(path)} "
                     + "|| { echo failed; cat >/dev/null; exit 1; }";
        using var command = ssh.CreateCommand(Prologue + script, encoding);
        command.CommandTimeout = Timeout.InfiniteTimeSpan;
        var execution = command.ExecuteAsync(CancellationToken.None);
        Observe(execution);
        var input = command.CreateInputStream();
        var writing = Task.CompletedTask;
        bool ended;
        try
        {
            writing = Task.Run(() => input.WriteByte((byte)'\n'), CancellationToken.None);
            Observe(writing);
            await writing.WaitAsync(timeout, ct).ConfigureAwait(false);
            var opened = Task.Run(() => command.OutputStream.ReadByte() == 'r', CancellationToken.None);
            Observe(opened);
            if (await opened.WaitAsync(timeout, ct).ConfigureAwait(false))
            {
                var buffer = new byte[BlockSize];
                // Any error text means that the file could not be written (e.g. disk full).
                while (!execution.IsCompleted && command.ExtendedOutputStream.Length == 0)
                {
                    var count = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (count == 0) break;
                    await onBlock(count, ct).ConfigureAwait(false);
                    writing = Task.Run(() => input.Write(buffer, 0, count), CancellationToken.None);
                    Observe(writing);
                    await writing.WaitAsync(timeout, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ended = await EndInputAsync(writing, input, execution).ConfigureAwait(false);
        }
        if (!ended) throw new TimeoutException();
        await execution.ConfigureAwait(false);
        if (command.ExitStatus != 0) throw Failure("PUT", command.Error);
    }

    /// <summary>Closes the input, so the remote command finishes and the session stays usable, also after a cancel.
    /// If a write or the command hangs, the session is dropped (returns false).</summary>
    private async Task<bool> EndInputAsync(Task writing, Stream input, Task execution)
    {
        try
        {
            if (!writing.IsCompleted) await writing.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            input.Dispose();
            await execution.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            Dispose();
            return false;
        }
        catch (Exception ex) when (ex is SshException or SocketException or IOException or ObjectDisposedException)
        {
            // The connection is gone; the caller gets that error from the write or the command.
            Dispose();
            return execution.IsCompleted;
        }
    }

    // ---------------------------------------------------------------- plumbing

    private async Task<string> RunAsync(string verb, string script, CancellationToken ct)
    {
        var (status, output, error) = await ExecuteAsync(script, ct).ConfigureAwait(false);
        return status == 0 ? output : throw Failure(verb, error);
    }

    private async Task<(int? Status, string Output, string Error)> ExecuteAsync(string script, CancellationToken ct)
    {
        using var command = ssh.CreateCommand(Prologue + script, encoding);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        await command.ExecuteAsync(linked.Token).ConfigureAwait(false);
        return (command.ExitStatus, command.Result, command.Error);
    }

    internal static string Quote(string path) => $"'{path.Replace("'", @"'\''")}'";

    private static string LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";

    private static bool IsNotFound(string error) =>
        error.Contains("No such file", StringComparison.OrdinalIgnoreCase)
        || error.Contains("nonexistent directory", StringComparison.OrdinalIgnoreCase); // BusyBox shell

    private static SftpErrorException Failure(string verb, string error)
    {
        if (IsNotFound(error))
            return new SftpErrorException(Lang.T($"'{verb}': Datei oder Verzeichnis nicht gefunden", $"'{verb}': no such file or directory"), true);
        if (error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            return new SftpErrorException(Lang.T($"'{verb}': Zugriff verweigert", $"'{verb}': permission denied"), true);
        var reason = LastLine(error) is { Length: > 0 } line ? line : Lang.T("Befehl fehlgeschlagen", "command failed");
        return new SftpErrorException($"'{verb}': {reason}", false);
    }

    /// <summary>An abandoned operation may fail later; that must not surface as an unobserved exception.</summary>
    private static void Observe(Task task) =>
        _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    public void Dispose()
    {
        try { ssh.Dispose(); }
        catch (Exception ex) when (ex is SshException or SocketException or IOException or ObjectDisposedException) { }
    }
}
