using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using AetherSalon.Desktop.Behaviors;
using AetherSalon.Desktop.Services;
using AetherSalon.Desktop.ViewModels;

namespace AetherSalon.Desktop;

public partial class MainWindow : Window
{
    private readonly ShellViewModel _vm;

    public MainWindow(ShellViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        vm.Dialogs.PropertyChanged += OnDialogChanged;
        vm.PropertyChanged += OnShellChanged;
        PreviewMouseDown += (_, _) => vm.RegisterActivity();
        PreviewKeyDown += OnPreviewKeyDown;
        StateChanged += (_, _) => Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        UpdateSyncBrush();
    }

    /// <summary>Fades the splash away once the database and settings are ready.</summary>
    public void CompleteStartup()
    {
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(Anim.ReduceMotion ? 1 : 380));
        fade.Completed += (_, _) => Splash.Visibility = Visibility.Collapsed;
        Splash.BeginAnimation(OpacityProperty, fade);
    }

    private void OnDialogChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DialogService.Current) && _vm.Dialogs.Current is not null)
            Dispatcher.BeginInvoke(() => Anim.PopIn(DialogCard));
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.SyncBrush)) UpdateSyncBrush();
    }

    private void UpdateSyncBrush() => SyncIcon.SetResourceReference(TextBlock.ForegroundProperty, _vm.SyncBrush);

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        _vm.RegisterActivity();
        if (e.Key == Key.Escape && _vm.Dialogs.Current is { } dialog)
        {
            dialog.CancelCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.L && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && !_vm.IsLocked)
        {
            _vm.LockCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
