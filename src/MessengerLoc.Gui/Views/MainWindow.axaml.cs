using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using MessengerLoc.Gui.ViewModels;

namespace MessengerLoc.Gui.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.ScrollToBottomRequested += () =>
            {
                Dispatcher.UIThread.Post(
                    () => MessagesScrollViewer?.ScrollToEnd(),
                    DispatcherPriority.Background);
            };
        }
    }

    private void ComposerBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            if (DataContext is MainWindowViewModel vm && vm.SendMessageCommand.CanExecute(null))
            {
                vm.SendMessageCommand.Execute(null);
            }
        }
    }
}
