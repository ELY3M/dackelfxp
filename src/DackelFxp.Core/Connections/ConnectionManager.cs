using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DackelFxp.Core.Settings;
using DackelFxp.Core.Sites;
using DackelFxp.Ftp;
using DackelFxp.Ftp.Protocol;
using DackelFxp.Ftp.Transfer;
using DackelFxp.Sftp;

namespace DackelFxp.Core.Connections;

public enum CertificateDecision { Reject, AcceptOnce, AcceptAlways }

/// <summary>Asks the user about an untrusted server certificate or SSH host key (implemented by the UI).</summary>
public interface ICertificatePrompt
{
    Task<CertificateDecision> AskAsync(Site site, X509Certificate2 certificate, SslPolicyErrors errors);

    /// <summary>An SFTP server presented a host key that is not trusted yet.
    /// <paramref name="previousKey"/> is set if the site had trusted a different key before (possible attack).</summary>
    Task<CertificateDecision> AskHostKeyAsync(Site site, SshHostKey key, string? previousKey) =>
        Task.FromResult(CertificateDecision.Reject);
}

/// <summary>Asks for the password of a site that does not store it (implemented by the UI).</summary>
public interface IPasswordPrompt
{
    /// <summary>Null = canceled. <paramref name="error"/> is set if the previous password was refused.</summary>
    Task<string?> AskAsync(Site site, string? error);
}

/// <summary>The user canceled the password prompt. Retrying would only ask again.</summary>
public sealed class LoginCanceledException(Site site)
    : FtpException(Lang.T($"Anmeldung bei {site.DisplayName} abgebrochen: kein Passwort angegeben", $"Login to {site.DisplayName} canceled: no password entered"));

public sealed record SiteLogEntry(Site Site, int Connection, FtpLogEntry Entry);

/// <summary>A connection borrowed from the pool. Dispose returns it.</summary>
public sealed class PooledConnection : IAsyncDisposable
{
    private readonly ConnectionManager.SitePool _pool;
    private int _returned;

    internal PooledConnection(ConnectionManager.SitePool pool, IRemoteClient client, int number)
    {
        _pool = pool;
        Client = client;
        Number = number;
    }

    public IRemoteClient Client { get; }
    public int Number { get; }
    public Site Site => _pool.Site;

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _returned, 1) == 0 ? _pool.ReturnAsync(this) : ValueTask.CompletedTask;
}

/// <summary>Connection pools per site, keep-alive, idle disconnect, certificate trust and speed limits.</summary>
public sealed class ConnectionManager : IAsyncDisposable
{
    private readonly ConcurrentDictionary<Guid, SitePool> _pools = new();
    private readonly ConcurrentDictionary<string, bool> _sessionTrusted = new();
    private readonly SemaphoreSlim _promptLock = new(1, 1);
    private readonly SiteStore _sites;
    private readonly SettingsStore _settings;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _maintenance;

    public ConnectionManager(SiteStore sites, SettingsStore settings, ICertificatePrompt? prompt = null)
    {
        _sites = sites;
        _settings = settings;
        CertificatePrompt = prompt;
        GlobalLimiter = new BandwidthLimiter(settings.Current.GlobalSpeedLimitKb * 1024L);
        _maintenance = MaintenanceLoopAsync(_cts.Token);
    }

    public ICertificatePrompt? CertificatePrompt { get; set; }
    public IPasswordPrompt? PasswordPrompt { get; set; }
    public BandwidthLimiter GlobalLimiter { get; }
    public event Action<SiteLogEntry>? Log;
    /// <summary>Raised when connections of a site are opened or closed.</summary>
    public event Action<Site>? ConnectionsChanged;

    public Task<PooledConnection> RentAsync(Site site, CancellationToken ct = default) =>
        _pools.GetOrAdd(site.Id, _ => new SitePool(this, site)).RentAsync(site, ct);

    public int ConnectionCount(Guid siteId) => _pools.TryGetValue(siteId, out var p) ? p.OpenCount : 0;

    /// <summary>
    /// How many connections to <paramref name="site"/> are free right now. The engine only starts items
    /// whose connections are available, so the queue does not show "running" items that merely wait.
    /// </summary>
    public int FreeConnections(Site site) =>
        _pools.TryGetValue(site.Id, out var pool) ? pool.FreeSlots(site) : Math.Max(1, site.MaxConnections);

    public BandwidthLimiter GetDownloadLimiter(Site site) =>
        _pools.GetOrAdd(site.Id, _ => new SitePool(this, site)).DownloadLimiter;

    public BandwidthLimiter GetUploadLimiter(Site site) =>
        _pools.GetOrAdd(site.Id, _ => new SitePool(this, site)).UploadLimiter;

    public void ApplySpeedLimits()
    {
        GlobalLimiter.BytesPerSecond = _settings.Current.GlobalSpeedLimitKb * 1024L;
        foreach (var pool in _pools.Values) pool.ApplySpeedLimits();
    }

    public async Task DisconnectAsync(Guid siteId)
    {
        foreach (var key in _sessionPasswords.Keys.Where(k => k.SiteId == siteId).ToList()) _sessionPasswords.TryRemove(key, out _);
        if (_pools.TryRemove(siteId, out var pool)) await pool.CloseAllAsync().ConfigureAwait(false);
    }

    public async Task DisconnectAllAsync()
    {
        foreach (var id in _pools.Keys.ToList()) await DisconnectAsync(id).ConfigureAwait(false);
    }

    internal IRemoteClient CreateClient(Site site, string password, bool skipSftp = false) =>
        site.IsSftp ? new SftpRemoteClient(CreateSftpOptions(site, password, skipSftp)) : new FtpClient(CreateOptions(site, password));

    internal SftpOptions CreateSftpOptions(Site site, string password, bool skipSftp = false) => new()
    {
        Host = site.Host,
        Port = site.Port,
        User = site.LoginUser,
        Password = password,
        PrivateKeyPath = site.PrivateKeyPath,
        PrivateKeyPassphrase = site.KeyPassphrase,
        HostKeyValidator = key => ValidateHostKey(site, key),
        SkipSftp = skipSftp,
        Encoding = site.Encoding is "" or "auto" ? null : Encoding.GetEncoding(site.Encoding),
    };

    internal FtpOptions CreateOptions(Site site, string password) => new()
    {
        Host = site.Host,
        Port = site.Port,
        User = site.LoginUser,
        Password = password,
        TlsMode = site.TlsMode,
        ProtectData = site.ProtectData,
        TlsProtocols = site.TlsVersion switch
        {
            TlsVersion.Tls12 => System.Security.Authentication.SslProtocols.Tls12,
            TlsVersion.Tls13 => System.Security.Authentication.SslProtocols.Tls13,
            _ => System.Security.Authentication.SslProtocols.None,
        },
        ClearControlChannel = site.ClearControlChannel,
        CertificateValidator = (cert, chain, errors) => ValidateCertificate(site, cert, errors),
        ClientCertificatePath = site.ClientCertificatePath,
        ClientCertificatePassphrase = site.ClientCertificatePassphrase,
        DataMode = site.DataMode,
        PassiveUseControlHost = site.PassiveUseControlHost,
        ActiveExternalIp = _settings.Current.ActiveExternalIp,
        ActivePortMin = _settings.Current.ActivePortMin,
        ActivePortMax = _settings.Current.ActivePortMax,
        LoginCommands = site.LoginCommands.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        ListMethod = site.ListMethod,
        PretMode = site.PretMode,
        Encoding = site.Encoding is "" or "auto" ? null : Encoding.GetEncoding(site.Encoding),
        TimeZoneOffset = TimeSpan.FromHours(site.TimeZoneOffsetHours),
    };

    // ---------------------------------------------------------------- passwords that are not stored

    /// <summary>Includes the login target: a password is never sent to another server after the site was edited.</summary>
    private readonly record struct PasswordKey(Guid SiteId, string User, string Host, int Port);

    /// <summary>A password the user entered; kept in memory until the site is disconnected.</summary>
    internal sealed class SessionPassword(string value)
    {
        public string Value { get; } = value;
        /// <summary>The server accepted it once, so a later refusal has another reason (e.g. too many connections).</summary>
        public volatile bool Accepted;
    }

    private readonly ConcurrentDictionary<PasswordKey, SessionPassword> _sessionPasswords = new();
    private readonly Dictionary<PasswordKey, Task<SessionPassword?>> _pendingPasswords = [];
    private readonly SemaphoreSlim _passwordDialogLock = new(1, 1);

    private static PasswordKey KeyOf(Site site) => new(site.Id, site.User, site.Host, site.Port);

    /// <summary>Returns the password entered earlier or asks for it. Parallel connections share one prompt and its result.</summary>
    internal async Task<SessionPassword> GetSessionPasswordAsync(Site site, string? error, CancellationToken ct)
    {
        var key = KeyOf(site);
        Task<SessionPassword?>? pending;
        lock (_pendingPasswords)
        {
            if (_sessionPasswords.TryGetValue(key, out var known)) return known;
            if (!_pendingPasswords.TryGetValue(key, out pending))
                _pendingPasswords[key] = pending = Task.Run(() => AskPasswordAsync(site, key, error), CancellationToken.None);
        }
        return await pending.WaitAsync(ct).ConfigureAwait(false) ?? throw new LoginCanceledException(site);
    }

    internal void ForgetSessionPassword(Site site, SessionPassword password) =>
        _sessionPasswords.TryRemove(new KeyValuePair<PasswordKey, SessionPassword>(KeyOf(site), password));

    private async Task<SessionPassword?> AskPasswordAsync(Site site, PasswordKey key, string? error)
    {
        SessionPassword? result = null;
        // One dialog at a time, also for different sites.
        await _passwordDialogLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (PasswordPrompt is { } prompt && await prompt.AskAsync(site, error).ConfigureAwait(false) is { } value)
                result = new SessionPassword(value);
            return result;
        }
        finally
        {
            _passwordDialogLock.Release();
            lock (_pendingPasswords)
            {
                if (result is not null) _sessionPasswords[key] = result;
                _pendingPasswords.Remove(key);
            }
        }
    }

    private static bool IsLoginFailure(Exception ex) =>
        ex is FtpCommandException { Command: "PASS", Reply.IsPermanentError: true } or SftpErrorException { IsLoginFailure: true };

    private bool ValidateCertificate(Site site, X509Certificate2 cert, SslPolicyErrors errors)
    {
        var fingerprint = Fingerprint(cert);
        if (site.TrustedCertificate == fingerprint || _sessionTrusted.ContainsKey(fingerprint)) return true;
        if (CertificatePrompt is null) return false;

        // Called from the TLS handshake on a pool thread; prompts are serialized so parallel connections ask once.
        _promptLock.Wait();
        try
        {
            if (_sessionTrusted.ContainsKey(fingerprint)) return true;
            var decision = CertificatePrompt.AskAsync(site, cert, errors).GetAwaiter().GetResult();
            if (decision == CertificateDecision.Reject) return false;
            _sessionTrusted[fingerprint] = true;
            if (decision == CertificateDecision.AcceptAlways)
            {
                site.TrustedCertificate = fingerprint;
                if (!site.IsTemporary && _sites.Find(site.Id) is not null) _sites.Save();
            }
            return true;
        }
        finally
        {
            _promptLock.Release();
        }
    }

    private bool ValidateHostKey(Site site, SshHostKey key)
    {
        var sessionKey = $"ssh|{site.Host}:{site.Port}|{key.Id}";
        if (site.TrustedHostKey == key.Id || _sessionTrusted.ContainsKey(sessionKey)) return true;
        if (CertificatePrompt is null) return false;

        // Called from the SSH handshake on a pool thread; prompts are serialized so parallel connections ask once.
        _promptLock.Wait();
        try
        {
            if (_sessionTrusted.ContainsKey(sessionKey)) return true;
            var previous = string.IsNullOrEmpty(site.TrustedHostKey) ? null : site.TrustedHostKey;
            var decision = CertificatePrompt.AskHostKeyAsync(site, key, previous).GetAwaiter().GetResult();
            if (decision == CertificateDecision.Reject) return false;
            _sessionTrusted[sessionKey] = true;
            if (decision == CertificateDecision.AcceptAlways)
            {
                site.TrustedHostKey = key.Id;
                if (!site.IsTemporary && _sites.Find(site.Id) is not null) _sites.Save();
            }
            return true;
        }
        finally
        {
            _promptLock.Release();
        }
    }

    public static string Fingerprint(X509Certificate2 cert) =>
        Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));

    private async Task MaintenanceLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                foreach (var pool in _pools.Values)
                {
                    try { await pool.MaintainAsync(_settings.Current.IdleDisconnectMinutes, ct).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is FtpException or OperationCanceledException) { }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _maintenance.ConfigureAwait(false); } catch (OperationCanceledException) { }
        await DisconnectAllAsync().ConfigureAwait(false);
    }

    internal sealed class SitePool
    {
        private readonly ConnectionManager _owner;
        private readonly ConnectionSlots _slots;
        private readonly ConcurrentBag<(IRemoteClient Client, int Number)> _idle = [];
        private readonly ConcurrentDictionary<IRemoteClient, int> _all = new();
        private int _counter;
        /// <summary>"host:port" that turned out to have no SFTP, so further connections need not try it and log in twice.</summary>
        private volatile string? _noSftpServer;

        public SitePool(ConnectionManager owner, Site site)
        {
            _owner = owner;
            Site = site;
            _slots = new ConnectionSlots(Math.Max(1, site.MaxConnections));
            DownloadLimiter = new BandwidthLimiter(0, owner.GlobalLimiter);
            UploadLimiter = new BandwidthLimiter(0, owner.GlobalLimiter);
            ApplySpeedLimits();
        }

        public Site Site { get; private set; }
        public BandwidthLimiter DownloadLimiter { get; }
        public BandwidthLimiter UploadLimiter { get; }
        public int OpenCount => _all.Count;

        /// <summary>Connections that could be rented right now without waiting (using the site's current limit).</summary>
        public int FreeSlots(Site site) => Math.Max(1, site.MaxConnections) - _slots.InUse;

        public void ApplySpeedLimits()
        {
            DownloadLimiter.BytesPerSecond = Site.DownloadLimitKb * 1024L;
            UploadLimiter.BytesPerSecond = Site.UploadLimitKb * 1024L;
        }

        public async Task<PooledConnection> RentAsync(Site site, CancellationToken ct)
        {
            Site = site;
            ApplySpeedLimits();
            // The limit may have been changed in the site manager since the pool was created.
            _slots.Capacity = Math.Max(1, site.MaxConnections);
            await _slots.AcquireAsync(ct).ConfigureAwait(false);
            try
            {
                while (_idle.TryTake(out var idle))
                {
                    if (idle.Client.IsConnected) return new PooledConnection(this, idle.Client, idle.Number);
                    await DropAsync(idle.Client).ConfigureAwait(false);
                }

                var number = Interlocked.Increment(ref _counter);
                var client = await ConnectAsync(site, number, ct).ConfigureAwait(false);
                _all[client] = number;
                site.LastConnected = DateTimeOffset.Now;
                _owner.ConnectionsChanged?.Invoke(Site);
                return new PooledConnection(this, client, number);
            }
            catch
            {
                _slots.Release();
                throw;
            }
        }

        /// <summary>Opens a new connection. If the password is not stored, a refused one is asked for again.</summary>
        private async Task<IRemoteClient> ConnectAsync(Site site, int number, CancellationToken ct)
        {
            string? error = null;
            var server = $"{site.Host}:{site.Port}";
            while (true)
            {
                var entered = site.LoginType == SiteLoginType.AskPassword
                    ? await _owner.GetSessionPasswordAsync(site, error, ct).ConfigureAwait(false)
                    : null;
                var client = _owner.CreateClient(site, entered?.Value ?? site.LoginPassword, _noSftpServer == server);
                client.Log += e => _owner.Log?.Invoke(new SiteLogEntry(Site, number, e));
                try
                {
                    await client.ConnectAsync(ct).ConfigureAwait(false);
                    if (entered is not null) entered.Accepted = true;
                    if (client is SftpRemoteClient { UsesShell: true }) _noSftpServer = server;
                    return client;
                }
                catch (Exception ex)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    if (entered is null or { Accepted: true } || !IsLoginFailure(ex)) throw;
                    _owner.ForgetSessionPassword(site, entered);
                    error = ex.Message;
                }
            }
        }

        public async ValueTask ReturnAsync(PooledConnection connection)
        {
            try
            {
                if (connection.Client.IsConnected && _all.ContainsKey(connection.Client))
                    _idle.Add((connection.Client, connection.Number));
                else
                    await DropAsync(connection.Client).ConfigureAwait(false);
            }
            finally
            {
                _slots.Release();
            }
        }

        public async Task MaintainAsync(int idleDisconnectMinutes, CancellationToken ct)
        {
            var keepAlive = TimeSpan.FromSeconds(Math.Max(5, Site.KeepAliveSeconds));
            var idleLimit = idleDisconnectMinutes > 0 ? TimeSpan.FromMinutes(idleDisconnectMinutes) : TimeSpan.MaxValue;
            var keep = new List<(IRemoteClient, int)>();
            while (_idle.TryTake(out var entry))
            {
                var idleFor = DateTimeOffset.Now - entry.Client.LastActivity;
                if (!entry.Client.IsConnected || idleFor > idleLimit)
                {
                    await DisconnectAsync(entry.Client).ConfigureAwait(false);
                    continue;
                }
                if (Site.KeepAliveSeconds > 0 && idleFor > keepAlive)
                {
                    try { await entry.Client.TryKeepAliveAsync(ct).ConfigureAwait(false); }
                    catch (FtpException) { await DisconnectAsync(entry.Client).ConfigureAwait(false); continue; }
                }
                keep.Add(entry);
            }
            foreach (var entry in keep) _idle.Add(entry);
        }

        public async Task CloseAllAsync()
        {
            foreach (var client in _all.Keys.ToList()) await DisconnectAsync(client).ConfigureAwait(false);
        }

        private async Task DisconnectAsync(IRemoteClient client)
        {
            try { await client.DisconnectAsync().ConfigureAwait(false); } catch (FtpException) { }
            await DropAsync(client).ConfigureAwait(false);
        }

        private async Task DropAsync(IRemoteClient client)
        {
            if (_all.TryRemove(client, out _)) _owner.ConnectionsChanged?.Invoke(Site);
            await client.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Counting gate like SemaphoreSlim, but the capacity can be changed at runtime.</summary>
internal sealed class ConnectionSlots(int capacity)
{
    private readonly Lock _lock = new();
    private readonly LinkedList<TaskCompletionSource> _waiters = new();
    private int _capacity = capacity;
    private int _inUse;

    public int InUse
    {
        get { lock (_lock) return _inUse; }
    }

    public int Capacity
    {
        get { lock (_lock) return _capacity; }
        set
        {
            lock (_lock)
            {
                _capacity = value;
                GrantWaiters();
            }
        }
    }

    public Task AcquireAsync(CancellationToken ct)
    {
        TaskCompletionSource tcs;
        LinkedListNode<TaskCompletionSource> node;
        lock (_lock)
        {
            if (_inUse < _capacity)
            {
                _inUse++;
                return Task.CompletedTask;
            }
            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            node = _waiters.AddLast(tcs);
        }
        if (ct.CanBeCanceled)
        {
            var registration = ct.Register(() =>
            {
                lock (_lock)
                {
                    // Only cancel if not granted in the meantime (then the slot belongs to the caller).
                    if (node.List is null) return;
                    _waiters.Remove(node);
                }
                tcs.TrySetCanceled(ct);
            });
            _ = tcs.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        }
        return tcs.Task;
    }

    public void Release()
    {
        lock (_lock)
        {
            _inUse--;
            GrantWaiters();
        }
    }

    private void GrantWaiters()
    {
        while (_inUse < _capacity && _waiters.First is { } first)
        {
            _waiters.RemoveFirst();
            _inUse++;
            first.Value.TrySetResult();
        }
    }
}
