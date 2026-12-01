using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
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

            desktop.Startup += async (_, _) =>
            {
                await node.StartAsync();
                vm.InitializeFromNode();
            };

            desktop.Exit += (_, _) =>
            {
                vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
