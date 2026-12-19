# FlashFXP sample files

Written by FlashFXP 5 with made-up data only (hosts, users, passwords and the client certificate are throwaway test values).

| File | Content |
|---|---|
| `Sites.dat` | Site manager file: nested folders, umlauts, a folder name with `/`, SFTP, one site per option |
| `Bookmarks.dat` | Bookmark of the site `München-Umlaute` |
| `Sites-export.ftp` | The same 23 sites as XML export |
| `Sites-password-protected.dat` | The same sites, protected with the password `test-master` (binary, not importable) |

## Format notes

- `Sites.dat` is an INI-like text file. `[UTF8/MIXED]` in the first line means UTF-8.
- Section name: the folder path, then the site name. Every folder starts with `0x7F` and ends with `0x1E` plus a space.
- Empty folders are not stored.
- `pass` is obfuscated (hex, a random first byte, XOR with a fixed key); the plain text is UTF-8.
- `notes` uses the control character `0x01` as line break. `Bookmarks.dat` uses the same section names.
- `LoginType`: 0 = anonymous, 1 = normal, 2 = prompt for password.
- `CP` = encoding, `delay` / `retry` = retry delay (s) / count, `DSL` / `USL` = download / upload limit, `cmd` = commands after login.
- `Sites-export.ftp` declares `windows-1252`, but the bytes are UTF-8. Passwords are plain text, folders are separated by `\`.
  It lacks bookmarks, encoding, retries, speed limits, commands after login and the client certificate.

`options` is a string with one digit per setting (index starts at 0). In on/off settings with a global default: 1 = off, 2 = on, 3 = global.

| Index | Setting |
|---|---|
| 0 | Data connection: 1 = active, 2 = passive, 3 = global |
| 4 | Keepalive: 1 = off, 2 = on, 3 = global |
| 14 | Encryption: 0 = none, 1 = implicit, 2 = AUTH SSL, 3 = AUTH TLS |
| 15 / 16 / 17 | Encrypt listings / transfers / site-to-site: 0 = off, 1 = on |
| 32 / 33 | Upload / download limit active |
| 34 | Clear command channel (CCC) |
| 38 | 1 = SFTP |
| 42 | List command: 0 = auto, 1 = LIST, 2 = MLSD, 3 = STAT -L |
| 47 | Site-to-site: 0 = direct (FXP), 1 = indirect |
| 48 | Use site IP for passive mode: 1 = off, 2 = on, 3 = global |
