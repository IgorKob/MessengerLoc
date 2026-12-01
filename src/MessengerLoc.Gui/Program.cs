using Avalonia;

namespace MessengerLoc.Gui;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        App.LaunchArgs = args;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
