using Avalonia;
using Avalonia.Media;

namespace DackelFxp.App;

internal static class Program
{
    public static string[] Args { get; private set; } = [];

    /// <summary>Value of a "--name value" command line option.</summary>
    public static string? Option(string name)
    {
        var idx = Array.FindIndex(Args, a => a.Equals("--" + name, StringComparison.OrdinalIgnoreCase));
        return idx >= 0 && idx + 1 < Args.Length ? Args[idx + 1] : null;
    }

    [STAThread]
    public static void Main(string[] args)
    {
        Args = args;
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        if (Environment.GetEnvironmentVariable("DACKELFXP_TRACE") is { Length: > 0 })
        {
            System.Diagnostics.Trace.Listeners.Add(new System.Diagnostics.TextWriterTraceListener(Console.Out));
            System.Diagnostics.Trace.AutoFlush = true;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        // Last step: nothing may be loaded from the program file any more once it has been replaced.
        App.Services?.PendingUpdate?.Install();
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        // Default font for everything (menus, popups, dialogs). It must exist on the system, otherwise
        // Avalonia throws as soon as a text falls back to it, hence one per platform.
        .With(new FontManagerOptions
        {
            DefaultFamilyName = OperatingSystem.IsWindows() ? "Consolas" : OperatingSystem.IsMacOS() ? "Menlo" : "DejaVu Sans Mono",
            FontFallbacks =
            [
                new FontFallback { FontFamily = new Avalonia.Media.FontFamily("DejaVu Sans Mono") },
                new FontFallback { FontFamily = new Avalonia.Media.FontFamily("Liberation Mono") },
            ],
        })
        .LogToTrace(Avalonia.Logging.LogEventLevel.Warning);
}
