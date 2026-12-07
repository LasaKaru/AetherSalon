using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AetherSalon.Desktop.Behaviors;
using AetherSalon.Desktop.ViewModels;

namespace AetherSalon.Desktop.Views;

public partial class LoginView : UserControl
{
    public LoginView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is INotifyPropertyChanged o) o.PropertyChanged -= OnVmChanged;
            if (e.NewValue is INotifyPropertyChanged n) n.PropertyChanged += OnVmChanged;
        };
        IsVisibleChanged += (_, _) => { if (IsVisible) Dispatcher.BeginInvoke(() => Focus()); };
        PreviewTextInput += OnText;
        PreviewKeyDown += OnKey;
    }

    private LoginViewModel? Vm => DataContext as LoginViewModel;

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LoginViewModel.ShakeCounter)) ShakePin();
        if (e.PropertyName == nameof(LoginViewModel.Selected) && Vm?.Selected is not null)
            Dispatcher.BeginInvoke(() => { Focus(); Anim.PopIn(PinHost); });
    }

    private void OnText(object sender, TextCompositionEventArgs e)
    {
        if (Vm?.HasSelection != true) return;
        foreach (var ch in e.Text.Where(char.IsDigit)) Vm.DigitCommand.Execute(ch.ToString());
        e.Handled = true;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        switch (e.Key)
        {
            case Key.Back when Vm.HasSelection: Vm.BackspaceCommand.Execute(null); e.Handled = true; break;
            case Key.Enter when Vm.HasSelection: Vm.SubmitCommand.Execute(null); e.Handled = true; break;
            case Key.Escape when Vm.HasSelection: Vm.BackCommand.Execute(null); e.Handled = true; break;
        }
    }

    private void ShakePin()
    {
        if (Anim.ReduceMotion) return;
        var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(420) };
        double[] xs = { 0, -14, 12, -9, 7, -4, 0 };
        for (var i = 0; i < xs.Length; i++)
            a.KeyFrames.Add(new EasingDoubleKeyFrame(xs[i], KeyTime.FromPercent(i / (double)(xs.Length - 1))));
        Shake.BeginAnimation(TranslateTransform.XProperty, a);
    }
}
