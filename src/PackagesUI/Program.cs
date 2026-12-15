using Avalonia;

namespace PackagesUI;

internal sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex);
            throw;
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static void WriteCrashLog(Exception ex)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "PackagesUI-crash.log");
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {ex}{Environment.NewLine}");
        }
        catch (IOException)
        {
            // Nothing else to do.
        }
    }
}
