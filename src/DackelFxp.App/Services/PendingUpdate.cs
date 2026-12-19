using System.ComponentModel;
using System.Diagnostics;
using DackelFxp.Core.Updates;

namespace DackelFxp.App.Services;

/// <summary>A downloaded update that is installed when the program exits.</summary>
public sealed class PendingUpdate(string program, bool restart)
{
    /// <summary>Command line option that tells the restarted program why the update failed.</summary>
    public const string FailedOption = "update-failed";

    public void Install()
    {
        // Runtime libraries are read from the program file on first use. Use the process API once
        // before the file is replaced, so that the restart below needs nothing more from it.
        using (var self = Process.GetCurrentProcess()) _ = self.Id;
        var start = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var arg in ArgumentsWithoutFailure()) start.ArgumentList.Add(arg);

        try { UpdateInstaller.Apply(program); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            start.ArgumentList.Add("--" + FailedOption);
            start.ArgumentList.Add(ex.Message);
        }
        if (!restart) return;
        try { Process.Start(start)?.Dispose(); }
        catch (Win32Exception ex) { Console.Error.WriteLine($"DackelFXP: restart failed: {ex.Message}"); }
    }

    private static IEnumerable<string> ArgumentsWithoutFailure()
    {
        for (var i = 0; i < Program.Args.Length; i++)
        {
            if (Program.Args[i] == "--" + FailedOption) i++;
            else yield return Program.Args[i];
        }
    }
}
