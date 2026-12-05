using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MessengerLoc.Gui.ViewModels;

namespace MessengerLoc.Gui.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        PropertyChanged += OnWindowPropertyChanged;
        ComposerBox.AddHandler(InputElement.KeyDownEvent, ComposerBox_KeyDown, RoutingStrategies.Tunnel);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty)
        {
            Padding = WindowState == WindowState.Maximized ? OffScreenMargin : new Thickness(0);
        }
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

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is MainWindowViewModel vm)
        {
            if (vm.IsGroupModalOpen)
            {
                vm.CloseGroupModalCommand.Execute(null);
                e.Handled = true;
            }
            else if (vm.IsProfileModalOpen)
            {
                vm.CloseProfileModalCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void ModalBackdrop_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && vm.IsProfileModalOpen)
        {
            vm.CloseProfileModalCommand.Execute(null);
        }
    }

    private void GroupBackdrop_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && vm.IsGroupModalOpen)
        {
            vm.CloseGroupModalCommand.Execute(null);
        }
    }

    private void ModalCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
    }

    private void JoinPublicRoomBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Guid groupId } && DataContext is MainWindowViewModel vm)
        {
            vm.JoinPublicRoomCommand.Execute(groupId);
        }
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        BeginMoveDrag(e);
    }

    private void MinimizeBtn_Click(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeBtn_Click(object? sender, RoutedEventArgs e) =>
        ToggleMaximize();

    private void CloseBtn_Click(object? sender, RoutedEventArgs e) =>
        Close();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void ComposerBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            if (DataContext is MainWindowViewModel vm)
            {
                vm.DraftText = ComposerBox.Text ?? string.Empty;
                if (vm.SendMessageCommand.CanExecute(null))
                {
                    vm.SendMessageCommand.Execute(null);
                }
            }
        }
    }
}
