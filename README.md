<img src="tools/icon/dackelfxp-1024.png" alt="DackelFXP" width="128" align="right">

# DackelFXP

**English** | [Deutsch](README.de.md)

## 🚀 Looking for more features? Get [DaxelFXP](https://github.com/Woozy-Numbat/DaxelFXP)!

**DackelFXP is no longer getting new features. [DaxelFXP](https://github.com/Woozy-Numbat/DaxelFXP) by Woozy-Numbat is an independently developed continuation.**

> **Note:** DackelFXP is a small personal project for a few friends and already does everything they need. Pull requests are not accepted.

FTP/FTPS/SFTP/FXP client in C# / .NET 10 with an Avalonia UI – runs on Windows, Linux and macOS (tested: Windows 11, Ubuntu 24.04; macOS builds are untested).
Modeled after FlashFXP: two browser panes, site manager, transfer queue and site-to-site transfers including secure FXP.

## Features

- **Protocols:** FTP, FTPS explicit (`AUTH TLS`) and implicit (port 990), `PROT P/C`, `CCC`, TLS 1.2/1.3
  - Automatic fallback to TLS 1.2 when the server requires session reuse on data connections (e.g. vsftpd `require_ssl_reuse`)
  - Certificate check with a dialog; fingerprints can be trusted per site
  - Login with a stored password, with a password asked for on connect, or anonymously; commands after login per site
  - Client certificates per site (`.pfx`/`.p12` or `.pem` with private key, optionally with passphrase)
- **SFTP** (SSH, via [SSH.NET](https://github.com/sshnet/SSH.NET)): login with password and/or private key file (OpenSSH, PKCS#8 or PuTTY `.ppk`, optionally with passphrase); the host key is checked with a dialog on first connect and can be trusted per site – a changed key is reported as a warning
  - **Servers without SFTP** (e.g. cameras and routers running Dropbear): DackelFXP switches automatically to shell commands (`ls`, `mv`, `rm`, `cat`, `dd` ...), similar to the SCP mode of WinSCP, but with resume; BusyBox is enough
- **FXP:** site to site, **secure FXP via SSCN (PASV or PORT side) and CPSV**, `PRET` (drftpd), resume via `REST`, fallback to the opposite PASV direction. The working variant is remembered per site pair.
- **Data connections:** PASV, EPSV, PORT, EPRT, port range and external IP for active mode (*Settings → Connection*), NAT correction for private PASV addresses
- **Listings:** MLSD, `LIST -al`, `STAT -l`; parsers for Unix (incl. glftpd/drftpd), Windows/IIS and MLSD; time zone and character set per site
- **Recursive search:** searches all subfolders of a site (context menu or `LIST -AR` in the command line); open folders, download or queue files straight from the results
- **FlashFXP import** (site manager): sites from a `.ftp` export or `Sites.dat`, with a preview to pick single sites or folders; existing sites are kept
- **Site to site through this computer:** FXP needs two FTP servers. If one side is SFTP or has direct FXP switched off in the site manager, the data runs through DackelFXP instead (download and upload at the same time, with byte progress and resume); a notice explains this before the first such transfer
- **Queue:** download, upload and FXP, folders are expanded recursively, several parallel slots, retries with delay, speed limits (global, and per site for download and upload), save and load, pause, reorder
- **File exists:** separate rules for a smaller, equal or larger target (resume, skip, overwrite, rename, ask)
- **Skiplists / priorities:** wildcards and regex, e.g. `.sfv`/`.nfo` first, `Sample` last
- **Statistics** (menu *Statistics*, own window): downloaded, uploaded and FXP amounts for today, this week, month, year and all time, average speed, files and failures per period, a chart of the last 30 days, top sites, largest file, fastest transfer, busiest day and hour, upload/download ratio. Stored in a local SQLite database (`stats.db` in the configuration folder).
- **Tools:** folder comparison with highlighting, "queue differences", SFV check (CRC32), custom commands with placeholders (`%p %f %d %s %1`), raw commands, CHMOD, view/edit with automatic upload after saving, scheduler (start/stop the queue at set times), ident server
- **Command line** below the log: raw and custom commands to the site of the left or right pane; replies appear in the log (history with ↑/↓, completion with Tab). The *Commands* menu offers common FTP commands and the saved ones; `LIST`, `NLST` and `MLSD` open their output in a window
- **Security:** passwords encrypted with AES-GCM, optionally protected by a master password (PBKDF2); file names from a server listing are validated before anything is written locally, so a malicious server cannot place files outside the target folder
- **Updates:** looks for a new version on startup (at most once a day, can be switched off under *Settings → General*) or via *Help → Check for updates*. On Windows DackelFXP replaces its own `.exe` after comparing the SHA-256 checksum, on Linux and macOS it opens the download page. The check asks the GitHub API and sends no data about you or your sites
- **UI:** drag & drop between panes and from the system file manager, bookmarks, filter, colored protocol log per connection, dark/light theme, each also in a high-contrast variant, configurable font (default Consolas) and list font size, optional "sort all links on top", German/English (switchable live under *Tools → Language*)

## Keyboard shortcuts

| Key | Action |
|---|---|
| F4 / F8 | Site manager / quick connect |
| Enter, Backspace | Open, go up one level |
| Ctrl+T / Ctrl+Q | Transfer / add to queue |
| F2, F3, F5, F7, Del | Rename, view/edit, refresh, new folder, delete |
| Ctrl+L | Path bar |
| Ctrl+M | Compare folders |
| Ctrl+K | Command line |
| F9 / Shift+F9 | Start / stop queue |
| Middle mouse button | One folder up |
| Mouse "back" button | Previous folder |
| Drag & drop | Between the panes: download, upload or FXP |
| Typing in the list | Jumps to the first entry starting with the typed text (same letter again: next match) |
| Right-click on a column header | Show/hide columns; drag a header to move the column |

## Build and run

Requires a .NET 10 SDK, version 10.0.405 or newer (set in `global.json`, so releases always bundle a patched runtime).

```bash
dotnet build
dotnet run --project src/DackelFxp.App
```

Command line options:

- `--config <folder>` (or environment variable `DACKELFXP_CONFIG`): separate configuration folder, e.g. for a portable installation
- `--left <site>` / `--right <site>`: connect to a site on startup

Default configuration folder: `%APPDATA%\DackelFxp` (Windows), `~/.config/dackelfxp` (Linux) or `~/Library/Application Support/dackelfxp` (macOS).

**Portable mode:** if a folder `data` exists next to `DackelFxp.exe` (macOS: next to `DackelFXP.app`), settings, sites and queue are stored there – e.g. for a USB stick. Under *Settings → General → Storage location* you can switch to portable mode, to any other folder or back to the default; the data is copied and DackelFXP restarts. `--config <folder>` (or the environment variable `DACKELFXP_CONFIG`) overrides everything.

### Publish (single file, no .NET runtime required)

```bash
dotnet publish src/DackelFxp.App -c Release -r win-x64 -o artifacts/win-x64   # or linux-x64, osx-arm64, ...
python tools/release.py     # all targets (Windows, Linux, macOS; x64 and ARM64) packed into releases/v<version>/
```

On macOS the app is not notarized. After unpacking, remove the download quarantine once: `xattr -dr com.apple.quarantine DackelFXP.app`

On Ubuntu the usual X11 libraries are required (`libx11-6 libice6 libsm6 libfontconfig1`); they are present on any desktop system. Consolas is usually not installed on Linux; the UI then falls back to DejaVu Sans Mono or Liberation Mono.

## Tests

```bash
dotnet test                       # unit tests incl. an in-process FTP server (TLS, SSCN, CPSV, PRET)
                                  # and headless UI tests (drag & drop, mouse buttons)
```

Integration tests on Ubuntu against two real vsftpd servers (FTPS with `require_ssl_reuse`, FXP, resume), an OpenSSH server (SFTP, relay between FTP and SFTP) and two Dropbear servers without SFTP (GNU tools and BusyBox):

```bash
docker compose -f tests/DackelFxp.IntegrationTests/docker/docker-compose.yml up --build --abort-on-container-exit --exit-code-from tests
```

For trying out the UI manually there are two test servers (FTP on port 2121, FTPS on port 2122):

```bash
dotnet run --project tools/DackelFxp.DevServer
```

## Project structure

```
src/DackelFxp.Ftp     Protocol stack (FtpClient, FxpTransfer, listing parsers, IRemoteClient) – no UI dependencies
src/DackelFxp.Sftp    SFTP client on top of SSH.NET (with a shell fallback), behind the same IRemoteClient interface
src/DackelFxp.Core    Sites, encryption, connection pool, queue/transfer engine, rules, scheduler, tools
src/DackelFxp.App     Avalonia UI (MVVM)
tests/                Unit and integration tests
tools/                Dev FTP server, icon generator, release script
```

## Known limitations

- No proxy/bouncer support; SFTP has no SSH agent (Pageant/ssh-agent) support
- Without an `sftp-server` on the remote side, a POSIX shell is required; accounts that only allow the `scp` command do not work
- Raw and custom commands (`SITE ...`) only work on FTP sites
- Secure FXP (SSCN/CPSV) is tested against the built-in test server, but not against real glftpd/drftpd/ioFTPD servers
- FXP transfers show no byte progress, only the elapsed time (the data flows directly between the servers)
- FlashFXP import: no password-protected files, bookmarks from `Bookmarks.dat` or client certificates; passwords are only taken from a `.ftp` export, sites from `Sites.dat` ask for them on connect

## Security

Please report vulnerabilities privately, see [SECURITY.md](SECURITY.md).
