<img src="tools/icon/dackelfxp-1024.png" alt="DackelFXP" width="128" align="right">

# DackelFXP

[English](README.md) | **Deutsch**

## 🚀 Du suchst mehr Funktionen? Nimm [DaxelFXP](https://github.com/Woozy-Numbat/DaxelFXP)!

**DackelFXP bekommt keine neuen Funktionen mehr. [DaxelFXP](https://github.com/Woozy-Numbat/DaxelFXP) von Woozy-Numbat ist eine unabhängig entwickelte Weiterführung.**

> **Hinweis:** DackelFXP ist ein kleines privates Projekt für ein paar Freunde und kann bereits alles, was sie brauchen. Pull Requests werden nicht angenommen.

FTP/FTPS/SFTP/FXP-Client in C# / .NET 10 mit Avalonia-Oberfläche – läuft auf Windows, Linux und macOS (getestet: Windows 11, Ubuntu 24.04; macOS-Builds ungetestet).
Vorbild ist FlashFXP: zwei Browser-Seiten, Site-Manager, Queue und Site-zu-Site-Transfers inklusive Secure FXP.

## Funktionen

- **Protokolle:** FTP, FTPS explizit (`AUTH TLS`) und implizit (Port 990), `PROT P/C`, `CCC`, TLS 1.2/1.3
  - Automatischer Wechsel auf TLS 1.2, wenn der Server Session-Reuse auf der Datenverbindung verlangt (z. B. vsftpd `require_ssl_reuse`)
  - Zertifikatsprüfung mit Dialog, Fingerprint pro Site speicherbar
  - Anmeldung mit gespeichertem Passwort, mit Passwortabfrage beim Verbinden oder anonym; Befehle nach dem Login pro Site
  - Client-Zertifikate pro Site (`.pfx`/`.p12` oder `.pem` mit privatem Schlüssel, optional mit Passphrase)
- **SFTP** (SSH, über [SSH.NET](https://github.com/sshnet/SSH.NET)): Anmeldung mit Passwort und/oder privater Schlüsseldatei (OpenSSH, PKCS#8 oder PuTTY `.ppk`, optional mit Passphrase); der Host-Key wird beim ersten Verbinden per Dialog geprüft und kann pro Site gespeichert werden – ein geänderter Key wird als Warnung gemeldet
  - **Server ohne SFTP** (z. B. Kameras und Router mit Dropbear): DackelFXP wechselt automatisch auf Shell-Befehle (`ls`, `mv`, `rm`, `cat`, `dd` ...), ähnlich dem SCP-Modus von WinSCP, aber mit Resume; BusyBox genügt
- **FXP:** Site-zu-Site, **Secure FXP per SSCN (PASV- oder PORT-Seite) und CPSV**, `PRET` (drftpd), Resume per `REST`, Fallback auf die andere PASV-Richtung. Die funktionierende Variante wird pro Site-Paar gemerkt.
- **Datenverbindung:** PASV, EPSV, PORT, EPRT, Port-Bereich und externe IP für aktiven Modus (*Einstellungen → Verbindung*), NAT-Korrektur bei privaten PASV-Adressen
- **Listing:** MLSD, `LIST -al`, `STAT -l`; Parser für Unix (inkl. glftpd/drftpd), Windows/IIS und MLSD; Zeitzone und Zeichensatz pro Site
- **Rekursive Suche:** durchsucht alle Unterordner einer Site (Kontextmenü oder `LIST -AR` in der Befehlszeile); Ordner öffnen, Dateien direkt aus den Treffern herunterladen oder in die Queue legen
- **FlashFXP-Import** (Site-Manager): Sites aus einem `.ftp`-Export oder der `Sites.dat`, mit Vorschau zur Auswahl einzelner Sites oder Ordner; vorhandene Sites bleiben erhalten
- **Site-zu-Site über diesen Rechner:** FXP braucht zwei FTP-Server. Ist eine Seite SFTP oder ist direktes FXP im Site-Manager abgeschaltet, laufen die Daten stattdessen durch DackelFXP (Download und Upload gleichzeitig, mit Byte-Fortschritt und Resume); vor der ersten solchen Übertragung erscheint ein Hinweis
- **Queue:** Download, Upload und FXP, Ordner werden rekursiv aufgelöst, mehrere parallele Slots, Retry mit Pause, Speedlimit (global, pro Site getrennt für Download und Upload), Speichern und Laden, Pausieren, Umsortieren
- **Datei existiert:** eigene Regel für Ziel kleiner, gleich groß oder größer (Fortsetzen, Überspringen, Überschreiben, Umbenennen, Nachfragen)
- **Skiplisten / Prioritäten:** Wildcard und Regex, z. B. `.sfv`/`.nfo` zuerst, `Sample` zuletzt
- **Statistik** (Menü *Statistik*, eigenes Fenster): Download-, Upload- und FXP-Mengen für heute, diese Woche, diesen Monat, dieses Jahr und gesamt, Durchschnittsgeschwindigkeit, Dateien und Fehler je Zeitraum, Diagramm der letzten 30 Tage, Top-Sites, größte Datei, schnellste Übertragung, stärkster Tag und aktivste Stunde, Upload/Download-Verhältnis. Gespeichert in einer lokalen SQLite-Datenbank (`stats.db` im Konfigurationsordner).
- **Werkzeuge:** Ordnervergleich mit Markierung, „Unterschiede in Queue", SFV-Prüfung (CRC32), Benutzerbefehle mit Platzhaltern (`%p %f %d %s %1`), Raw-Befehle, CHMOD, Anzeigen/Bearbeiten mit automatischem Upload nach dem Speichern, Planer (Queue zeitgesteuert starten/stoppen), Ident-Server
- **Sicherheit:** Passwörter AES-GCM-verschlüsselt, optional mit Master-Passwort (PBKDF2); Dateinamen aus Server-Listings werden geprüft, bevor lokal etwas geschrieben wird – ein bösartiger Server kann keine Dateien außerhalb des Zielordners ablegen
- **Updates:** sucht beim Start nach einer neuen Version (höchstens einmal täglich, abschaltbar unter *Einstellungen → Allgemein*) oder über *Hilfe → Nach Updates suchen*. Unter Windows ersetzt DackelFXP die eigene `.exe`, nachdem die SHA-256-Prüfsumme verglichen wurde, unter Linux und macOS öffnet es die Download-Seite. Die Prüfung fragt die GitHub-API und überträgt keine Daten über dich oder deine Sites
- **Oberfläche:** Drag & Drop zwischen den Seiten und aus dem Dateimanager, Lesezeichen, Filter, farbiges Protokoll pro Verbindung, helles/dunkles Design, beide auch in einer kontrastreichen Variante, einstellbare Schriftart (Standard Consolas) und Listen-Schriftgröße, optional Links oben sortieren, Deutsch/Englisch (live umschaltbar unter *Werkzeuge → Sprache*)
- **Befehlszeile** unter dem Log: Raw- und eigene Befehle an die Site der linken oder rechten Seite, Antworten erscheinen im Log (Verlauf mit ↑/↓, Vervollständigung mit Tab). Das Menü *Befehle* bietet gängige FTP-Befehle und die eigenen an; `LIST`, `NLST` und `MLSD` öffnen ihre Ausgabe in einem Fenster

## Tastenkürzel

| Taste | Aktion |
|---|---|
| F4 / F8 | Site-Manager / Schnellverbindung |
| Enter, Backspace | Öffnen, eine Ebene höher |
| Ctrl+T / Ctrl+Q | Übertragen / in die Queue |
| F2, F3, F5, F7, Entf | Umbenennen, Anzeigen/Bearbeiten, Aktualisieren, Neuer Ordner, Löschen |
| Ctrl+L | Pfadzeile |
| Ctrl+M | Ordner vergleichen |
| Ctrl+K | Befehlszeile |
| F9 / Shift+F9 | Queue starten / stoppen |
| Mittlere Maustaste | Einen Ordner höher |
| Maus-Zurück-Taste | Vorheriger Ordner |
| Drag & Drop | Zwischen den Seiten: Download, Upload oder FXP |
| Tippen in der Liste | Springt zum ersten Eintrag, der so anfängt (gleicher Buchstabe nochmal: nächster Treffer) |
| Rechtsklick auf Spaltenkopf | Spalten ein-/ausblenden; Spaltenkopf ziehen verschiebt die Spalte |

## Bauen und starten

Benötigt ein .NET-10-SDK, Version 10.0.405 oder neuer (festgelegt in `global.json`, damit Releases immer eine gepatchte Runtime enthalten).

```bash
dotnet build
dotnet run --project src/DackelFxp.App
```

Programmoptionen:

- `--config <ordner>` (oder Umgebungsvariable `DACKELFXP_CONFIG`): eigener Konfigurationsordner, z. B. für eine portable Installation
- `--left <site>` / `--right <site>`: beim Start mit einer Site verbinden

Standard-Konfiguration: `%APPDATA%\DackelFxp` (Windows), `~/.config/dackelfxp` (Linux) bzw. `~/Library/Application Support/dackelfxp` (macOS).

**Portabler Modus:** Gibt es neben `DackelFxp.exe` (macOS: neben `DackelFXP.app`) einen Ordner `data`, liegen Einstellungen, Sites und Queue dort – z. B. für einen USB-Stick. Unter *Einstellungen → Allgemein → Speicherort* lässt sich auf portabel, einen beliebigen Ordner oder zurück auf den Standard umstellen; die Daten werden kopiert und DackelFXP startet neu. `--config <ordner>` (bzw. die Umgebungsvariable `DACKELFXP_CONFIG`) hat immer Vorrang.

### Veröffentlichen (Single-File, ohne installierte .NET-Runtime)

```bash
dotnet publish src/DackelFxp.App -c Release -r win-x64 -o artifacts/win-x64   # oder linux-x64, osx-arm64, ...
python tools/release.py     # alle Ziele (Windows, Linux, macOS; x64 und ARM64) gepackt nach releases/v<version>/
```

Unter macOS ist die App nicht notarisiert. Nach dem Entpacken einmal die Download-Quarantäne entfernen: `xattr -dr com.apple.quarantine DackelFXP.app`

Unter Ubuntu werden die üblichen X11-Bibliotheken benötigt (`libx11-6 libice6 libsm6 libfontconfig1`), auf einem Desktop-System sind sie vorhanden. Consolas ist unter Linux meist nicht installiert; dann wird DejaVu Sans Mono bzw. Liberation Mono verwendet.

## Tests

```bash
dotnet test                       # Unit-Tests inkl. In-Process-FTP-Server (TLS, SSCN, CPSV, PRET)
                                  # und Headless-UI-Tests (Drag & Drop, Maustasten)
```

Integrationstests auf Ubuntu gegen zwei echte vsftpd-Server (FTPS mit `require_ssl_reuse`, FXP, Resume), einen OpenSSH-Server (SFTP, Relay zwischen FTP und SFTP) und zwei Dropbear-Server ohne SFTP (GNU-Tools und BusyBox):

```bash
docker compose -f tests/DackelFxp.IntegrationTests/docker/docker-compose.yml up --build --abort-on-container-exit --exit-code-from tests
```

Zum manuellen Ausprobieren der Oberfläche gibt es zwei Test-Server (FTP auf Port 2121, FTPS auf Port 2122):

```bash
dotnet run --project tools/DackelFxp.DevServer
```

## Projektstruktur

```
src/DackelFxp.Ftp     Protokoll-Stack (FtpClient, FxpTransfer, Listing-Parser, IRemoteClient) – ohne UI-Abhängigkeiten
src/DackelFxp.Sftp    SFTP-Client auf Basis von SSH.NET (mit Shell-Fallback), hinter derselben IRemoteClient-Schnittstelle
src/DackelFxp.Core    Sites, Verschlüsselung, Connection-Pool, Queue/Transfer-Engine, Regeln, Planer, Tools
src/DackelFxp.App     Avalonia-GUI (MVVM)
tests/                Unit- und Integrationstests
tools/                Dev-FTP-Server, Icon-Generator, Release-Skript
```

## Bekannte Grenzen

- Keine Proxy-/Bouncer-Unterstützung; bei SFTP keine Unterstützung für SSH-Agenten (Pageant/ssh-agent)
- Ohne `sftp-server` auf der Gegenseite wird eine POSIX-Shell gebraucht; Zugänge, die nur den Befehl `scp` erlauben, funktionieren nicht
- Raw- und Benutzerbefehle (`SITE ...`) funktionieren nur bei FTP-Sites
- Secure FXP (SSCN/CPSV) ist gegen den eingebauten Test-Server geprüft, aber nicht gegen echte glftpd/drftpd/ioFTPD-Server
- FXP-Transfers zeigen keinen Byte-Fortschritt, nur die Laufzeit (die Daten fließen direkt zwischen den Servern)
- FlashFXP-Import: keine passwortgeschützten Dateien, Lesezeichen aus `Bookmarks.dat` oder Client-Zertifikate; Passwörter kommen nur aus einem `.ftp`-Export, Sites aus der `Sites.dat` fragen beim Verbinden danach

## Sicherheit

Sicherheitslücken bitte privat melden, siehe [SECURITY.md](SECURITY.md).
