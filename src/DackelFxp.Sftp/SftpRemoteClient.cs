using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using DackelFxp.Ftp;
using DackelFxp.Ftp.Listing;
using DackelFxp.Ftp.Protocol;
using DackelFxp.Ftp.Transfer;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace DackelFxp.Sftp;

/// <summary>
/// SFTP client (SSH.NET underneath) behind the same <see cref="IRemoteClient"/> as the FTP stack.
/// One instance = one SSH session with one SFTP channel. All public operations are serialized.
/// If the server has no SFTP, the same operations run as shell commands (<see cref="ShellSession"/>).
/// </summary>
public sealed class SftpRemoteClient(SftpOptions options) : IRemoteClient
{
    private const int CopyBufferSize = 64 * 1024;

    private readonly SemaphoreSlim _opLock = new(1, 1);
    private SftpClient? _sftp;
    private ShellSession? _shell;
    private string _home = "/";
    private bool _hostKeyRejected;

    public SftpOptions Options { get; } = options;
    public event Action<FtpLogEntry>? Log;

    public bool IsConnected => _sftp?.IsConnected == true || _shell?.IsConnected == true;
    /// <summary>The server has no SFTP; files are accessed through shell commands.</summary>
    public bool UsesShell => _shell is not null;
    public DateTimeOffset LastActivity { get; private set; } = DateTimeOffset.Now;
    public string WorkingDirectory { get; private set; } = "/";
    /// <summary>Host key of the current session (after connect).</summary>
    public SshHostKey? HostKey { get; private set; }
    public string? ServerVersion { get; private set; }

    // ---------------------------------------------------------------- connection

    public Task ConnectAsync(CancellationToken ct = default) => RunAsync("CONNECT", ConnectCoreAsync, ct);

    private async Task<bool> ConnectCoreAsync(CancellationToken ct)
    {
        if (IsConnected) return true;
        DisposeSession();
        _hostKeyRejected = false;
        WriteLog(FtpLogKind.Info, Lang.T($"Verbinde mit {Options.Host}:{Options.Port} (SFTP) ...", $"Connecting to {Options.Host}:{Options.Port} (SFTP) ..."));

        if (Options.SkipSftp)
        {
            await ConnectShellAsync(ct).ConfigureAwait(false);
            return true;
        }

        var info = CreateConnectionInfo();
        var sftp = new SftpClient(info) { OperationTimeout = Options.OperationTimeout };
        AttachHandlers(sftp);
        _sftp = sftp;

        try
        {
            await sftp.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (SshException ex) when (info.IsAuthenticated && ex is not (SshConnectionException or SshOperationTimeoutException or SftpException))
        {
            // The login worked, but the SFTP subsystem was refused or closed right away. Typical for embedded
            // devices running Dropbear without an sftp-server binary.
            DisposeSession();
            WriteLog(FtpLogKind.Info, Lang.T(
                $"Der Server bietet kein SFTP an ({ex.Message.TrimEnd('.')}) – Dateizugriff stattdessen über Shell-Befehle",
                $"The server does not offer SFTP ({ex.Message.TrimEnd('.')}) – accessing files through shell commands instead"));
            await ConnectShellAsync(ct).ConfigureAwait(false);
            return true;
        }
        ServerVersion = info.ServerVersion;
        WriteLog(FtpLogKind.Info, Lang.T(
            $"Angemeldet als {Options.User} ({info.ServerVersion}, {info.CurrentServerEncryption}, SFTP v{sftp.ProtocolVersion})",
            $"Logged in as {Options.User} ({info.ServerVersion}, {info.CurrentServerEncryption}, SFTP v{sftp.ProtocolVersion})"));
        _home = sftp.WorkingDirectory is { Length: > 0 } home ? home : "/";
        WorkingDirectory = _home;
        return true;
    }

    private async Task ConnectShellAsync(CancellationToken ct)
    {
        var info = CreateConnectionInfo();
        var ssh = new SshClient(info);
        AttachHandlers(ssh);
        var shell = new ShellSession(ssh, info.Encoding, Options.OperationTimeout);
        try
        {
            await ssh.ConnectAsync(ct).ConfigureAwait(false);
            _home = await shell.InitializeAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            shell.Dispose();
            throw;
        }
        _shell = shell;
        ServerVersion = info.ServerVersion;
        WriteLog(FtpLogKind.Info, Lang.T(
            $"Angemeldet als {Options.User} ({info.ServerVersion}, {info.CurrentServerEncryption}, Shell-Modus ohne SFTP)",
            $"Logged in as {Options.User} ({info.ServerVersion}, {info.CurrentServerEncryption}, shell mode without SFTP)"));
        WorkingDirectory = _home;
    }

    private ConnectionInfo CreateConnectionInfo()
    {
        var methods = new List<AuthenticationMethod>();
        if (Options.PrivateKeyPath.Length > 0) methods.Add(new PrivateKeyAuthenticationMethod(Options.User, LoadKey()));
        if (Options.Password.Length > 0)
        {
            methods.Add(new PasswordAuthenticationMethod(Options.User, Options.Password));
            // Many servers only offer keyboard-interactive; answer every prompt with the password.
            var interactive = new KeyboardInteractiveAuthenticationMethod(Options.User);
            interactive.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts) prompt.Response = Options.Password;
            };
            methods.Add(interactive);
        }
        if (methods.Count == 0) methods.Add(new NoneAuthenticationMethod(Options.User));

        var info = new ConnectionInfo(Options.Host, Options.Port, Options.User, [.. methods])
        {
            Timeout = Options.ConnectTimeout,
            Encoding = Options.Encoding ?? Encoding.UTF8,
        };
        info.AuthenticationBanner += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.BannerMessage)) WriteLog(FtpLogKind.Reply, e.BannerMessage.TrimEnd());
        };
        return info;
    }

    private void AttachHandlers(BaseClient client)
    {
        client.HostKeyReceived += (_, e) =>
        {
            var key = new SshHostKey(e.HostKeyName, e.FingerPrintSHA256, e.KeyLength);
            HostKey = key;
            WriteLog(FtpLogKind.Tls, Lang.T($"Host-Key: {key.Id} ({key.KeyLength} Bit)", $"Host key: {key.Id} ({key.KeyLength} bit)"));
            e.CanTrust = Options.HostKeyValidator?.Invoke(key) == true;
            _hostKeyRejected = !e.CanTrust;
            if (!e.CanTrust) WriteLog(FtpLogKind.Error, Lang.T("Host-Key nicht vertrauenswürdig – Verbindung abgelehnt", "Host key not trusted – connection refused"));
        };
        client.ErrorOccurred += (_, e) => WriteLog(FtpLogKind.Error, e.Exception.Message);
    }

    private PrivateKeyFile LoadKey()
    {
        try
        {
            return Options.PrivateKeyPassphrase.Length > 0
                ? new PrivateKeyFile(Options.PrivateKeyPath, Options.PrivateKeyPassphrase)
                : new PrivateKeyFile(Options.PrivateKeyPath);
        }
        catch (SshPassPhraseNullOrEmptyException ex)
        {
            throw new SftpErrorException(Lang.T("Der Schlüssel ist verschlüsselt – bitte die Passphrase angeben", "The key is encrypted – please enter its passphrase"), true, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SftpErrorException(Lang.T($"Schlüsseldatei nicht lesbar: {ex.Message}", $"Cannot read key file: {ex.Message}"), true, ex);
        }
        catch (Exception ex) when (ex is SshException or ArgumentException or FormatException or System.Security.Cryptography.CryptographicException)
        {
            throw new SftpErrorException(Lang.T($"Schlüsseldatei ungültig oder Passphrase falsch: {ex.Message}", $"Invalid key file or wrong passphrase: {ex.Message}"), true, ex);
        }
    }

    public async Task DisconnectAsync()
    {
        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_sftp is { IsConnected: true } sftp)
            {
                try { sftp.Disconnect(); }
                catch (Exception ex) when (ex is SshException or SocketException or IOException or ObjectDisposedException) { }
                WriteLog(FtpLogKind.Info, Lang.T("Getrennt", "Disconnected"));
            }
            else if (Shell is not null)
            {
                WriteLog(FtpLogKind.Info, Lang.T("Getrennt", "Disconnected"));
            }
            DisposeSession();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<bool> TryKeepAliveAsync(CancellationToken ct = default)
    {
        if (!await _opLock.WaitAsync(0, ct).ConfigureAwait(false)) return false;
        try
        {
            if (!IsConnected) return false;
            // A real round trip (not just an SSH ignore message), so a dead session is noticed.
            try
            {
                if (Shell is { } shell) await shell.PingAsync(ct).ConfigureAwait(false);
                else await Session.GetAttributesAsync(WorkingDirectory, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not FtpException && !ct.IsCancellationRequested) { throw Translate("KEEPALIVE", ex); }
            LastActivity = DateTimeOffset.Now;
            return true;
        }
        finally
        {
            _opLock.Release();
        }
    }

    // ---------------------------------------------------------------- directories

    public Task<string> GetWorkingDirectoryAsync(CancellationToken ct = default) =>
        RunAsync("PWD", _ => Task.FromResult(_home), ct);

    public Task ChangeDirectoryAsync(string path, CancellationToken ct = default) =>
        RunAsync("CD " + path, async c => { await ChangeDirectoryCoreAsync(path, c).ConfigureAwait(false); return true; }, ct);

    private async Task ChangeDirectoryCoreAsync(string path, CancellationToken ct)
    {
        if (Shell is { } shell)
        {
            WorkingDirectory = await shell.ResolveDirectoryAsync(Absolute(path), ct).ConfigureAwait(false);
            return;
        }
        var sftp = Session;
        // Resolves "..", links and relative paths on the server and fails if it is not a directory.
        await sftp.ChangeDirectoryAsync(path, ct).ConfigureAwait(false);
        WorkingDirectory = sftp.WorkingDirectory;
    }

    public Task<List<FtpListItem>> ListAsync(string? path = null, CancellationToken ct = default) =>
        RunAsync("LIST " + (path ?? WorkingDirectory), async c =>
        {
            if (Shell is { } shell)
            {
                var (directory, entries) = await shell.ListAsync(Absolute(path ?? ""), c).ConfigureAwait(false);
                WorkingDirectory = directory;
                WriteLog(FtpLogKind.Reply, Lang.T($"{entries.Count} Einträge", $"{entries.Count} entries"));
                return entries;
            }
            if (!string.IsNullOrEmpty(path) && path != WorkingDirectory)
                await ChangeDirectoryCoreAsync(path, c).ConfigureAwait(false);
            var (items, _) = await ReadListingAsync(WorkingDirectory, null, c).ConfigureAwait(false);
            WriteLog(FtpLogKind.Reply, Lang.T($"{items.Count} Einträge", $"{items.Count} entries"));
            return items;
        }, ct);

    public Task<(string Path, List<FtpListItem> Items)> BrowseAsync(string path, IProgress<int>? progress, CancellationToken ct) =>
        RunAsync("LIST " + path, async c =>
        {
            var requested = Absolute(path);
            if (Shell is { } shell)
            {
                var listing = await shell.ListAsync(requested, c).ConfigureAwait(false);
                if (listing.Items.Count > 0) progress?.Report(listing.Items.Count);
                WriteLog(FtpLogKind.Reply, Lang.T($"{listing.Items.Count} Einträge", $"{listing.Items.Count} entries"));
                return listing;
            }
            var (items, matchesRequestedPath) = await ReadListingAsync(requested, progress, c).ConfigureAwait(false);
            // SSH.NET already resolves and opens the directory while listing. For a path that
            // differs from the requested one (or an empty listing), resolve it explicitly.
            var actual = matchesRequestedPath || requested == WorkingDirectory
                ? requested : (await Session.GetAsync(requested, c).ConfigureAwait(false)).FullName;
            actual = actual.TrimEnd('/');
            WriteLog(FtpLogKind.Reply, Lang.T($"{items.Count} Einträge", $"{items.Count} entries"));
            return (actual.Length == 0 ? "/" : actual, items);
        }, ct);

    private async Task<(List<FtpListItem> Items, bool MatchesRequestedPath)> ReadListingAsync(
        string path, IProgress<int>? progress, CancellationToken ct)
    {
        var prefix = path.EndsWith('/') ? path : path + '/';
        var items = new List<FtpListItem>();
        var matchesRequestedPath = false;
        var lastReport = Stopwatch.GetTimestamp();
        var reported = 0;
        await foreach (var file in Session.ListDirectoryAsync(path, ct).ConfigureAwait(false))
        {
            matchesRequestedPath = matchesRequestedPath ||
                file.FullName.AsSpan(0, file.FullName.Length - file.Name.Length).SequenceEqual(prefix);
            if (file.Name is "." or "..") continue;
            items.Add(ToItem(file));
            if (progress is null || reported > 0 && Stopwatch.GetElapsedTime(lastReport) < TimeSpan.FromMilliseconds(100)) continue;
            reported = items.Count;
            progress.Report(reported);
            lastReport = Stopwatch.GetTimestamp();
        }
        if (progress is not null && reported != items.Count) progress.Report(items.Count);
        return (items, matchesRequestedPath);
    }

    private static FtpListItem ToItem(ISftpFile file) => new()
    {
        Name = file.Name,
        Type = file.IsSymbolicLink ? FtpItemType.Link : file.IsDirectory ? FtpItemType.Directory : FtpItemType.File,
        Size = file.IsDirectory ? 0 : file.Length,
        Modified = file.LastWriteTime,
        Permissions = FormatMode(file.Attributes),
        Owner = file.UserId.ToString(CultureInfo.InvariantCulture),
        Group = file.GroupId.ToString(CultureInfo.InvariantCulture),
    };

    internal static string FormatMode(SftpFileAttributes a)
    {
        static char Bit(bool set, char c) => set ? c : '-';
        var type = a.IsDirectory ? 'd' : a.IsSymbolicLink ? 'l' : a.IsBlockDevice ? 'b' : a.IsCharacterDevice ? 'c'
            : a.IsNamedPipe ? 'p' : a.IsSocket ? 's' : '-';
        return string.Concat(type,
            Bit(a.OwnerCanRead, 'r'), Bit(a.OwnerCanWrite, 'w'), Bit(a.OwnerCanExecute, 'x'),
            Bit(a.GroupCanRead, 'r'), Bit(a.GroupCanWrite, 'w'), Bit(a.GroupCanExecute, 'x'),
            Bit(a.OthersCanRead, 'r'), Bit(a.OthersCanWrite, 'w'), Bit(a.OthersCanExecute, 'x'));
    }

    public Task MakeDirectoryAsync(string path, CancellationToken ct = default) =>
        RunAsync("MKDIR " + path, async c =>
        {
            await (Shell is { } shell ? shell.MakeDirectoryAsync(Absolute(path), c) : Session.CreateDirectoryAsync(path, c)).ConfigureAwait(false);
            return true;
        }, ct);

    public async Task<bool> TryMakeDirectoryAsync(string path, CancellationToken ct = default)
    {
        try
        {
            await MakeDirectoryAsync(path, ct).ConfigureAwait(false);
            return true;
        }
        catch (SftpErrorException)
        {
            return false;
        }
    }

    public Task RemoveDirectoryAsync(string path, CancellationToken ct = default) =>
        RunAsync("RMDIR " + path, async c =>
        {
            await (Shell is { } shell ? shell.RemoveDirectoryAsync(Absolute(path), c) : Session.DeleteDirectoryAsync(path, c)).ConfigureAwait(false);
            return true;
        }, ct);

    public Task DeleteFileAsync(string path, CancellationToken ct = default) =>
        RunAsync("RM " + path, async c =>
        {
            await (Shell is { } shell ? shell.DeleteFileAsync(Absolute(path), c) : Session.DeleteFileAsync(path, c)).ConfigureAwait(false);
            return true;
        }, ct);

    public Task RenameAsync(string from, string to, CancellationToken ct = default) =>
        RunAsync($"RENAME {from} -> {to}", async c =>
        {
            await (Shell is { } shell ? shell.RenameAsync(Absolute(from), Absolute(to), c) : Session.RenameFileAsync(from, to, c)).ConfigureAwait(false);
            return true;
        }, ct);

    public Task SetPermissionsAsync(string path, string mode, CancellationToken ct = default)
    {
        // SSH.NET takes the octal digits as a decimal number (755 means rwxr-xr-x).
        if (mode.Length != 3 || mode.Any(ch => ch is < '0' or > '7'))
            throw new SftpErrorException(Lang.T($"Ungültige Rechte '{mode}' (erwartet z. B. 644 oder 755)", $"Invalid mode '{mode}' (expected e.g. 644 or 755)"), true);
        var value = short.Parse(mode, CultureInfo.InvariantCulture);
        return RunAsync($"CHMOD {mode} {path}", async c =>
        {
            if (Shell is { } shell) await shell.SetPermissionsAsync(Absolute(path), mode, c).ConfigureAwait(false);
            else await Task.Run(() => Session.ChangePermissions(path, value), CancellationToken.None).ConfigureAwait(false);
            return true;
        }, ct);
    }

    public Task<long> GetSizeAsync(string path, CancellationToken ct = default) =>
        RunAsync("SIZE " + path, async c =>
        {
            if (Shell is { } shell)
                return await shell.StatAsync(Absolute(path), c).ConfigureAwait(false) is { IsDirectory: false } file ? file.Size : -1;
            try
            {
                var attributes = await Session.GetAttributesAsync(path, c).ConfigureAwait(false);
                return attributes.IsDirectory ? -1 : attributes.Size;
            }
            catch (SftpPathNotFoundException)
            {
                return -1L;
            }
        }, ct, quiet: true);

    public Task<bool> SetModifiedTimeAsync(string path, DateTime time, CancellationToken ct = default) =>
        RunAsync("SETSTAT " + path, async c =>
        {
            try
            {
                if (Shell is { } shell)
                {
                    await shell.SetModifiedTimeAsync(Absolute(path), time, c).ConfigureAwait(false);
                    return true;
                }
                var sftp = Session;
                var attributes = await sftp.GetAttributesAsync(path, c).ConfigureAwait(false);
                // Only changed fields are sent, so this sets the times and leaves size/owner/mode alone.
                attributes.LastWriteTime = time;
                attributes.LastAccessTime = time;
                await Task.Run(() => sftp.SetAttributes(path, attributes), c).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is SftpException or SftpErrorException)
            {
                // Not worth failing a finished transfer for (some servers refuse SETSTAT).
                WriteLog(FtpLogKind.Reply, Lang.T($"Zeitstempel nicht gesetzt: {ex.Message}", $"Timestamp not set: {ex.Message}"));
                return false;
            }
        }, ct);

    // ---------------------------------------------------------------- transfers

    public Task DownloadAsync(string remotePath, Stream target, long offset = 0, IProgress<long>? progress = null,
        BandwidthLimiter? limiter = null, CancellationToken ct = default) =>
        RunAsync("GET " + remotePath + (offset > 0 ? $" @{offset}" : ""), async c =>
        {
            if (Shell is { } shell)
            {
                await shell.DownloadAsync(Absolute(remotePath), target, offset, BlockHandler(offset, progress, limiter), limiter, c).ConfigureAwait(false);
                await target.FlushAsync(c).ConfigureAwait(false);
                return true;
            }
            await using var remote = await Session.OpenAsync(remotePath, FileMode.Open, FileAccess.Read, c).ConfigureAwait(false);
            if (offset > 0) remote.Seek(offset, SeekOrigin.Begin);
            await CopyAsync(remote, target, offset, progress, limiter, c).ConfigureAwait(false);
            return true;
        }, ct);

    public Task UploadAsync(Stream source, string remotePath, long offset = 0, IProgress<long>? progress = null,
        BandwidthLimiter? limiter = null, CancellationToken ct = default) =>
        RunAsync("PUT " + remotePath + (offset > 0 ? $" @{offset}" : ""), async c =>
        {
            if (Shell is { } shell)
            {
                await shell.UploadAsync(source, Absolute(remotePath), offset, BlockHandler(offset, progress, limiter), c).ConfigureAwait(false);
                return true;
            }
            var mode = offset > 0 ? FileMode.OpenOrCreate : FileMode.Create;
            await using var remote = await Session.OpenAsync(remotePath, mode, FileAccess.Write, c).ConfigureAwait(false);
            if (offset > 0)
            {
                remote.Seek(offset, SeekOrigin.Begin);
                if (source.CanSeek) source.Seek(offset, SeekOrigin.Begin);
            }
            await CopyAsync(source, remote, offset, progress, limiter, c).ConfigureAwait(false);
            return true;
        }, ct);

    /// <summary>Speed limit and progress for every block of a shell transfer.</summary>
    private Func<int, CancellationToken, ValueTask> BlockHandler(long offset, IProgress<long>? progress, BandwidthLimiter? limiter)
    {
        var total = offset;
        return async (count, ct) =>
        {
            if (limiter is not null) await limiter.WaitAsync(count, ct).ConfigureAwait(false);
            total += count;
            LastActivity = DateTimeOffset.Now;
            progress?.Report(total);
        };
    }

    private async Task CopyAsync(Stream from, Stream to, long startOffset, IProgress<long>? progress,
        BandwidthLimiter? limiter, CancellationToken ct)
    {
        var buffer = new byte[CopyBufferSize];
        var total = startOffset;
        while (true)
        {
            var read = await from.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (limiter is not null) await limiter.WaitAsync(read, ct).ConfigureAwait(false);
            await to.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
            LastActivity = DateTimeOffset.Now;
            progress?.Report(total);
        }
        await to.FlushAsync(ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>The shell session; null if the connection uses SFTP or is closed (then <see cref="Session"/> throws).</summary>
    private ShellSession? Shell => _shell is { IsConnected: true } shell ? shell : null;

    private string Absolute(string path) => path.Length == 0 ? WorkingDirectory : FtpPath.Combine(WorkingDirectory, path);

    private SftpClient Session => _sftp is { IsConnected: true } sftp
        ? sftp
        : throw new FtpConnectionException(Lang.T("Nicht verbunden", "Not connected"));

    private async Task<T> RunAsync<T>(string operation, Func<CancellationToken, Task<T>> action, CancellationToken ct, bool quiet = false)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!quiet) WriteLog(FtpLogKind.Command, operation);
            var result = await action(ct).ConfigureAwait(false);
            LastActivity = DateTimeOffset.Now;
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not FtpException)
        {
            var error = Translate(operation, ex);
            WriteLog(FtpLogKind.Error, error.Message);
            throw error;
        }
        catch (FtpException ex)
        {
            WriteLog(FtpLogKind.Error, ex.Message);
            throw;
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>Maps SSH.NET and socket errors to the exception types the rest of the program understands.</summary>
    private FtpException Translate(string operation, Exception ex)
    {
        var verb = operation.Split(' ', 2)[0];
        switch (ex)
        {
            case SftpPathNotFoundException:
                return new SftpErrorException(Lang.T($"'{verb}': Datei oder Verzeichnis nicht gefunden", $"'{verb}': no such file or directory"), true, ex);
            case SftpPermissionDeniedException:
                return new SftpErrorException(Lang.T($"'{verb}': Zugriff verweigert", $"'{verb}': permission denied"), true, ex);
            case SshAuthenticationException:
                return new SftpErrorException(Lang.T($"Anmeldung fehlgeschlagen: {ex.Message}", $"Login failed: {ex.Message}"), false, ex, isLoginFailure: true);
            case SshConnectionException when _hostKeyRejected:
                return new SftpErrorException(Lang.T("Host-Key abgelehnt", "Host key rejected"), true, ex);
            case SshConnectionException or SshOperationTimeoutException or SocketException or IOException or ObjectDisposedException or TimeoutException:
                DisposeSession();
                return new FtpConnectionException(Lang.T($"Verbindung verloren ({verb}): {ex.Message}", $"Connection lost ({verb}): {ex.Message}"), ex);
            case OperationCanceledException:
                DisposeSession();
                return new FtpConnectionException(Lang.T($"Zeitüberschreitung ({verb})", $"Timeout ({verb})"), ex);
            default:
                // SshException with a status from the server ("Failure", "Bad message", ...) and anything unexpected.
                return new SftpErrorException($"'{verb}': {ex.Message}", false, ex);
        }
    }

    private void DisposeSession()
    {
        Interlocked.Exchange(ref _shell, null)?.Dispose();
        var sftp = Interlocked.Exchange(ref _sftp, null);
        if (sftp is null) return;
        try { sftp.Dispose(); }
        catch (Exception ex) when (ex is SshException or SocketException or IOException or ObjectDisposedException) { }
    }

    private void WriteLog(FtpLogKind kind, string text) => Log?.Invoke(new FtpLogEntry(DateTimeOffset.Now, kind, text));

    public ValueTask DisposeAsync()
    {
        DisposeSession();
        _opLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
