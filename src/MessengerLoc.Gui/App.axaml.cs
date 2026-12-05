using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using MessengerLoc.Core;
using MessengerLoc.Core.Models;
using MessengerLoc.Gui.ViewModels;
using MessengerLoc.Gui.Views;

namespace MessengerLoc.Gui;

public partial class App : Application
{
    public static string[] LaunchArgs { get; set; } = [];

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var options = LaunchOptions.Parse(LaunchArgs);
            var node = new MessengerNode(options, ClientKind.Gui);
            var vm = new MainWindowViewModel(node);

            var window = new MainWindow
            {
                DataContext = vm
            };

            desktop.MainWindow = window;

            desktop.Startup += (_, _) =>
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await node.StartAsync().ConfigureAwait(false);
                        Dispatcher.UIThread.Post(() => vm.InitializeFromNode());
                    }
                    catch (Exception ex)
                    {
                        Dispatcher.UIThread.Post(() =>
                            vm.NetworkLogs.Insert(0, $"[Startup Error] {ex.Message}"));
                    }
                });
            };

            desktop.Exit += (_, _) =>
            {
                try
                {
                    Task.Run(() => vm.DisposeAsync().AsTask()).Wait(TimeSpan.FromMilliseconds(700));
                }
                catch
                {
                    // Never block UI shutdown on socket cleanup.
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
