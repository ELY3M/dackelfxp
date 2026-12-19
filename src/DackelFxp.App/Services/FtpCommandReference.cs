using DackelFxp.Ftp;

namespace DackelFxp.App.Services;

public sealed record FtpCommandInfo(string Command, string Template, string German, string English, string Options = "")
{
    public string Description => Lang.T(German, English);
    public string Label => $"{Command} — {Description}";
}

public static class FtpCommandReference
{
    public static IReadOnlyList<FtpCommandInfo> Entries { get; } =
    [
        new("LIST", "LIST", "Ausführliche Ordnerliste", "Detailed directory listing", "-al  -AR  -A  -a  -l  -R  -L  -n"),
        new("LIST -al", "LIST -al", "Versteckte Einträge im aktuellen Ordner", "Hidden entries in one directory"),
        new("LIST -AR", "LIST -AR", "Rekursiv mit versteckten Einträgen", "Recursive listing with hidden entries"),
        new("NLST", "NLST", "Nur Namen auflisten", "List names only"),
        new("MLSD", "MLSD", "Ordner maschinenlesbar auflisten", "Machine-readable directory listing"),
        new("MLST", "MLST %p", "Details zu einem Pfad", "Machine-readable details for one path"),
        new("STAT", "STAT %d", "Status oder Ordnerliste im Log", "Status or directory listing in the log", "-al"),
        new("HELP", "HELP", "FTP-Hilfe vom Server", "Ask the server for FTP help"),
        new("FEAT", "FEAT", "Unterstützte FTP-Erweiterungen", "Show supported FTP extensions"),
        new("SYST", "SYST", "Serversystem anzeigen", "Identify the server system"),
        new("PWD", "PWD", "Arbeitsverzeichnis anzeigen", "Show the working directory"),
        new("CWD", "CWD %1", "Arbeitsverzeichnis wechseln", "Change the working directory"),
        new("CDUP", "CDUP", "Zum übergeordneten Ordner wechseln", "Change to the parent directory"),
        new("SIZE", "SIZE %p", "Dateigröße abfragen", "Get the file size"),
        new("MDTM", "MDTM %p", "Änderungszeit einer Datei abfragen", "Get a file's modification time"),
        new("MKD", "MKD %1", "Ordner erstellen", "Create a directory"),
        new("RMD", "RMD %p", "Leeren Ordner löschen", "Remove an empty directory"),
        new("DELE", "DELE %p", "Datei löschen", "Delete a file"),
        new("RNFR", "RNFR %p", "Quelle für Umbenennung wählen", "Select the source for a rename"),
        new("RNTO", "RNTO %1", "Ziel für Umbenennung angeben", "Set the destination for a rename"),
        new("NOOP", "NOOP", "Verbindung prüfen", "Check the control connection"),
        new("SITE", "SITE ", "Serverspezifischen Befehl senden", "Send a server-specific command"),
        new("SITE HELP", "SITE HELP", "Serverspezifische Befehle anzeigen", "Ask the server for its SITE commands"),
        new("SITE CHMOD", "SITE CHMOD %1 %p", "Dateirechte ändern (serverabhängig)", "Change file permissions (server-dependent)"),
        new("SITE QUOTA", "SITE QUOTA", "Speicherlimit anzeigen (serverabhängig)", "Show storage quota (server-dependent)"),
        new("SITE WHO", "SITE WHO", "Verbundene Benutzer anzeigen (serverabhängig)", "Show connected users (server-dependent)"),
    ];

    public static IReadOnlyList<FtpCommandInfo> MenuEntries { get; } =
        [.. Entries.Where(entry => entry.Command is not ("RNFR" or "RNTO")),
            new("RNFR / RNTO", "", "Auswahl umbenennen", "Rename the selected entry")];

    /// <summary>True if the folder on display may look different afterwards. Unknown SITE commands count as well.</summary>
    public static bool MayChangeFolder(string command) => FtpClient.CommandVerb(command) switch
    {
        "DELE" or "RMD" or "XRMD" or "MKD" or "XMKD" or "RNTO" or "MFMT" => true,
        "SITE" => FtpClient.CommandVerb(command.Trim()[4..]) is not ("" or "HELP" or "WHO" or "QUOTA"),
        _ => false,
    };

    public static bool IsSftpListing(string command) =>
        command.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries) is [var verb, .. var options] &&
        verb.Equals("LIST", StringComparison.OrdinalIgnoreCase) &&
        (options.Length == 0 || options is ["-al"] or ["-AR"]);

    public static (string? Completion, string Hint) Suggest(string input, bool sftp = false)
    {
        var text = input.TrimStart();
        if (text.Length == 0) return (null, "");
        var prefix = text.TrimEnd();
        var verb = FtpClient.CommandVerb(prefix);
        var entries = sftp ? Entries.Where(entry => entry.Command.StartsWith("LIST", StringComparison.Ordinal)) : Entries;
        var command = entries.FirstOrDefault(entry => entry.Command == verb);
        if (command is null || verb == "SITE")
        {
            var match = entries.FirstOrDefault(entry => entry.Command.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && entry.Command.Length > prefix.Length);
            if (match is not null)
                return (match.Command + " ", $"Tab → {match.Command} · {match.Description}");
        }
        if (command is null) return (null, sftp ? Lang.T("Für SFTP: LIST -al oder LIST -AR", "For SFTP: LIST -al or LIST -AR") : "");

        var exact = entries.FirstOrDefault(entry => entry.Command.Equals(prefix, StringComparison.OrdinalIgnoreCase));
        if (command.Options.Length == 0)
            return (text == prefix && exact is not null ? exact.Command + " " : null, (exact ?? command).Label);

        var options = sftp ? "-al  -AR" : command.Options;
        var argument = prefix[verb.Length..].TrimStart();
        var option = argument.StartsWith('-') && !argument.Any(char.IsWhiteSpace) && text == prefix
            ? options.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(candidate =>
                candidate.Length > argument.Length && candidate.StartsWith(argument, StringComparison.Ordinal))
            : null;
        var suggestion = option is not null ? $"{verb} {option} " : text.Equals(verb, StringComparison.OrdinalIgnoreCase) ? verb + " " : null;
        var hint = option is null ? options : $"Tab → {option}   ·   {options}";
        return (suggestion, $"{hint}   ·   {command.Description}");
    }

    public static string HelpText() => Lang.T(
        "Befehle gelten für die gewählte Seite. Tab vervollständigt einen Vorschlag.\n" +
        "LIST -AR durchsucht Unterordner von FTP-, FTPS- und SFTP-Sites. Versteckte Einträge werden angezeigt, wenn der Server sie liefert.\n" +
        "Bei SFTP aktualisieren LIST und LIST -al den aktuellen Ordner.\n" +
        "-a versteckte Einträge einschließen · -A ohne . und .. · -l Langformat · -R rekursiv · -L Links folgen · -n numerische IDs\n" +
        "LIST, NLST und MLSD öffnen ihre Ausgabe in einem Textfenster. HELP, FEAT und SITE HELP fragen den Server ab.\n" +
        "Eigene Befehle verwenden eine Zeile pro Befehl und dieselbe Verbindung für die ganze Folge.\n" +
        "%f Name der Auswahl · %p vollständiger Pfad · %d aktueller Ordner · %s Site-Name · %1 abgefragter Wert",
        "Commands apply to the selected pane. Tab accepts a completion.\n" +
        "LIST -AR scans subfolders on FTP, FTPS, and SFTP. Hidden entries are included when the server returns them.\n" +
        "On SFTP, LIST and LIST -al refresh the current folder.\n" +
        "-a show hidden entries · -A omit . and .. · -l long format · -R recurse · -L follow links · -n numeric IDs\n" +
        "LIST, NLST, and MLSD open their output in a text window. HELP, FEAT, and SITE HELP query the server.\n" +
        "Saved commands run one line at a time on the same connection.\n" +
        "%f selected name · %p full path · %d current folder · %s site name · %1 prompted value")
        + "\n\n" + string.Join("\n", Entries.Select(entry => entry.Label));
}
