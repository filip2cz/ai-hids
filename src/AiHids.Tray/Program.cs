using AiHids.Core;

namespace AiHids.Tray;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        AiHidsPaths paths = AiHidsPaths.Resolve();
        bool startMinimized = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        bool openConsent = args.Any(a => a.Equals("--consent", StringComparison.OrdinalIgnoreCase));

        Application.Run(new TrayApplicationContext(paths, startMinimized, openConsent));
    }
}
