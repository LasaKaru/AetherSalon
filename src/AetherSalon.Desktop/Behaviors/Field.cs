using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AetherSalon.Desktop.Behaviors;

/// <summary>Attached metadata for text inputs: placeholder hint, leading icon glyph and Enter-to-execute.</summary>
public static class Field
{
    public static readonly DependencyProperty HintProperty =
        DependencyProperty.RegisterAttached("Hint", typeof(string), typeof(Field), new FrameworkPropertyMetadata(""));
    public static string GetHint(DependencyObject d) => (string)d.GetValue(HintProperty);
    public static void SetHint(DependencyObject d, string v) => d.SetValue(HintProperty, v);

    public static readonly DependencyProperty IconProperty =
        DependencyProperty.RegisterAttached("Icon", typeof(string), typeof(Field), new FrameworkPropertyMetadata(""));
    public static string GetIcon(DependencyObject d) => (string)d.GetValue(IconProperty);
    public static void SetIcon(DependencyObject d, string v) => d.SetValue(IconProperty, v);

    /// <summary>Runs the command when the user presses Enter inside the text box.</summary>
    public static readonly DependencyProperty EnterCommandProperty =
        DependencyProperty.RegisterAttached("EnterCommand", typeof(ICommand), typeof(Field), new PropertyMetadata(null, OnEnterCommandChanged));
    public static ICommand? GetEnterCommand(DependencyObject d) => (ICommand?)d.GetValue(EnterCommandProperty);
    public static void SetEnterCommand(DependencyObject d, ICommand? v) => d.SetValue(EnterCommandProperty, v);

    private static void OnEnterCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el || e.OldValue is not null) return;
        el.PreviewKeyDown += (s, args) =>
        {
            if (args.Key != Key.Enter) return;
            if (s is TextBox tb) tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            var cmd = GetEnterCommand((DependencyObject)s);
            if (cmd?.CanExecute(null) == true) { cmd.Execute(null); args.Handled = true; }
        };
    }

    /// <summary>Focuses the element as soon as it is loaded (dialogs, PIN pad, search).</summary>
    public static readonly DependencyProperty AutoFocusProperty =
        DependencyProperty.RegisterAttached("AutoFocus", typeof(bool), typeof(Field), new PropertyMetadata(false, OnAutoFocus));
    public static bool GetAutoFocus(DependencyObject d) => (bool)d.GetValue(AutoFocusProperty);
    public static void SetAutoFocus(DependencyObject d, bool v) => d.SetValue(AutoFocusProperty, v);

    private static void OnAutoFocus(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement fe && e.NewValue is true)
            fe.Loaded += (_, _) => fe.Dispatcher.BeginInvoke(() => { fe.Focus(); Keyboard.Focus(fe); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Two-way bindable password for PasswordBox (used for PIN prompts only).</summary>
    public static readonly DependencyProperty PasswordProperty =
        DependencyProperty.RegisterAttached("Password", typeof(string), typeof(Field),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnPasswordChanged));
    public static string? GetPassword(DependencyObject d) => (string?)d.GetValue(PasswordProperty);
    public static void SetPassword(DependencyObject d, string v) => d.SetValue(PasswordProperty, v);

    private static readonly DependencyProperty HookedProperty =
        DependencyProperty.RegisterAttached("Hooked", typeof(bool), typeof(Field), new PropertyMetadata(false));

    private static void OnPasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox pb) return;
        if (!(bool)pb.GetValue(HookedProperty))
        {
            pb.SetValue(HookedProperty, true);
            pb.PasswordChanged += (_, _) => SetPassword(pb, pb.Password);
        }
        var v = e.NewValue as string ?? "";
        if (pb.Password != v) pb.Password = v;
    }
}
