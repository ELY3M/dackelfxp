namespace DackelFxp.Core.Updates;

/// <summary>
/// Replaces the program file. Windows does not allow overwriting a running program, but renaming it:
/// the old file becomes "*.old" and is deleted on the next start.
/// </summary>
public static class UpdateInstaller
{
    /// <summary>The downloaded program waits here, next to the current one, so that the swap is a mere rename.</summary>
    public static string StagedFile(string program) => program + ".new";
    private static string OldFile(string program) => program + ".old";

    /// <summary>Only the published single-file program can replace itself, not a development build.</summary>
    public static bool IsSupported(string? program) =>
        OperatingSystem.IsWindows() && program is not null &&
        program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        !File.Exists(Path.Combine(AppContext.BaseDirectory, "DackelFxp.dll"));

    /// <summary>Swaps in the staged program. If that fails, the current one stays in place and the error is thrown.</summary>
    public static void Apply(string program)
    {
        var staged = StagedFile(program);
        if (!File.Exists(staged)) throw new FileNotFoundException("Staged update not found", staged);
        var old = OldFile(program);
        File.Move(program, old, overwrite: true);
        try { File.Move(staged, program); }
        catch
        {
            File.Move(old, program);
            throw;
        }
    }

    /// <summary>
    /// Removes what an earlier update left behind. The previous process may need a moment to exit,
    /// so the old program is tried several times.
    /// </summary>
    public static async Task CleanUpAsync(string program)
    {
        TryDelete(StagedFile(program) + ".zip");
        TryDelete(StagedFile(program));
        for (var attempt = 0; attempt < 10 && !TryDelete(OldFile(program)); attempt++)
            await Task.Delay(500).ConfigureAwait(false);
    }

    internal static bool TryDelete(string file)
    {
        try
        {
            File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
