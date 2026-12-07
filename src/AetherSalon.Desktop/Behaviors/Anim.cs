using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AetherSalon.Desktop.Services;

namespace AetherSalon.Desktop.Behaviors;

/// <summary>
/// Small, reusable motion primitives attached from XAML. Every animation is short (≤ 400 ms),
/// eased, and disabled globally when the owner turns on "Reduce motion".
/// </summary>
public static class Anim
{
    public static bool ReduceMotion { get; set; }

    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };

    // ───────────── Skeleton shimmer (pulsing placeholder) ─────────────
    public static readonly DependencyProperty ShimmerProperty =
        DependencyProperty.RegisterAttached("Shimmer", typeof(bool), typeof(Anim), new PropertyMetadata(false, OnShimmerChanged));
    public static bool GetShimmer(DependencyObject d) => (bool)d.GetValue(ShimmerProperty);
    public static void SetShimmer(DependencyObject d, bool v) => d.SetValue(ShimmerProperty, v);

    private static void OnShimmerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe || e.NewValue is not true) return;
        fe.Loaded += (_, _) =>
        {
            if (ReduceMotion) { fe.Opacity = 0.7; return; }
            fe.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.45, 1.0, TimeSpan.FromMilliseconds(850))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            });
        };
        fe.Unloaded += (_, _) => fe.BeginAnimation(UIElement.OpacityProperty, null);
    }

    // ───────────── Tactile press scale for buttons ─────────────
    public static readonly DependencyProperty PressScaleProperty =
        DependencyProperty.RegisterAttached("PressScale", typeof(bool), typeof(Anim), new PropertyMetadata(false, OnPressScaleChanged));
    public static bool GetPressScale(DependencyObject d) => (bool)d.GetValue(PressScaleProperty);
    public static void SetPressScale(DependencyObject d, bool v) => d.SetValue(PressScaleProperty, v);

    private static void OnPressScaleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el || e.NewValue is not true) return;
        el.PreviewMouseLeftButtonDown += (_, _) => ScaleTo(el, 0.965, 90);
        el.PreviewMouseLeftButtonUp += (_, _) => ScaleTo(el, 1, 160);
        el.MouseLeave += (_, _) => ScaleTo(el, 1, 160);
    }

    private static void ScaleTo(UIElement el, double to, int ms)
    {
        if (ReduceMotion) return;
        var st = EnsureScale(el);
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = EaseOut };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    private static ScaleTransform EnsureScale(UIElement el)
    {
        if (el.RenderTransform is ScaleTransform st && !st.IsFrozen) return st;
        st = new ScaleTransform(1, 1);
        el.RenderTransform = st;
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        return st;
    }

    // ───────────── Fade + rise on load (lists, cards) ─────────────
    public static readonly DependencyProperty FadeInOnLoadProperty =
        DependencyProperty.RegisterAttached("FadeInOnLoad", typeof(bool), typeof(Anim), new PropertyMetadata(false, OnFadeInChanged));
    public static bool GetFadeInOnLoad(DependencyObject d) => (bool)d.GetValue(FadeInOnLoadProperty);
    public static void SetFadeInOnLoad(DependencyObject d, bool v) => d.SetValue(FadeInOnLoadProperty, v);

    private static void OnFadeInChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement fe && e.NewValue is true)
            fe.Loaded += (_, _) => Entrance(fe, 0, 10, 240);
    }

    // ───────────── Slide in from the right (ticket lines) ─────────────
    public static readonly DependencyProperty SlideInOnLoadProperty =
        DependencyProperty.RegisterAttached("SlideInOnLoad", typeof(bool), typeof(Anim), new PropertyMetadata(false, OnSlideInChanged));
    public static bool GetSlideInOnLoad(DependencyObject d) => (bool)d.GetValue(SlideInOnLoadProperty);
    public static void SetSlideInOnLoad(DependencyObject d, bool v) => d.SetValue(SlideInOnLoadProperty, v);

    private static void OnSlideInChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement fe && e.NewValue is true)
            fe.Loaded += (_, _) => Entrance(fe, 36, 0, 320);
    }

    public static void Entrance(FrameworkElement fe, double fromX, double fromY, int ms, int delayMs = 0)
    {
        if (ReduceMotion) return;
        var tt = new TranslateTransform(fromX, fromY);
        fe.RenderTransform = tt;
        var begin = TimeSpan.FromMilliseconds(delayMs);
        var duration = TimeSpan.FromMilliseconds(ms);
        fe.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration) { BeginTime = begin, EasingFunction = EaseOut });
        if (fromX != 0) tt.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fromX, 0, duration) { BeginTime = begin, EasingFunction = EaseOut });
        if (fromY != 0) tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, duration) { BeginTime = begin, EasingFunction = EaseOut });
    }

    // ───────────── Smooth colour transition for status badges/cards ─────────────
    public static readonly DependencyProperty FillColorProperty =
        DependencyProperty.RegisterAttached("FillColor", typeof(Color), typeof(Anim), new PropertyMetadata(Colors.Transparent, OnFillColorChanged));
    public static Color GetFillColor(DependencyObject d) => (Color)d.GetValue(FillColorProperty);
    public static void SetFillColor(DependencyObject d, Color v) => d.SetValue(FillColorProperty, v);

    private static void OnFillColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border b) return;
        var to = (Color)e.NewValue;
        if (b.Background is SolidColorBrush brush && !brush.IsFrozen && !ReduceMotion)
            brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(to, TimeSpan.FromMilliseconds(420)) { EasingFunction = EaseOut });
        else
            b.Background = new SolidColorBrush(to);
    }

    // ───────────── Counting numbers on dashboards ─────────────
    public static readonly DependencyProperty NumberProperty =
        DependencyProperty.RegisterAttached("Number", typeof(double), typeof(Anim), new PropertyMetadata(double.NaN, OnNumberChanged));
    public static double GetNumber(DependencyObject d) => (double)d.GetValue(NumberProperty);
    public static void SetNumber(DependencyObject d, double v) => d.SetValue(NumberProperty, v);

    /// <summary>"money", "percent", or any .NET numeric format string (default N0).</summary>
    public static readonly DependencyProperty FormatProperty =
        DependencyProperty.RegisterAttached("Format", typeof(string), typeof(Anim), new PropertyMetadata("N0"));
    public static string GetFormat(DependencyObject d) => (string)d.GetValue(FormatProperty);
    public static void SetFormat(DependencyObject d, string v) => d.SetValue(FormatProperty, v);

    private static readonly DependencyProperty TweenProperty =
        DependencyProperty.RegisterAttached("Tween", typeof(double), typeof(Anim), new PropertyMetadata(0d, OnTween));

    private static void OnNumberChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        var to = (double)e.NewValue;
        if (double.IsNaN(to)) return;
        var from = e.OldValue is double o && !double.IsNaN(o) ? o : 0;
        if (ReduceMotion || !tb.IsLoaded && from == to)
        {
            tb.BeginAnimation(TweenProperty, null);
            tb.SetValue(TweenProperty, to);
            Render(tb, to);
            return;
        }
        tb.BeginAnimation(TweenProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(700))
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private static void OnTween(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock tb) Render(tb, (double)e.NewValue);
    }

    private static void Render(TextBlock tb, double value)
    {
        var fmt = GetFormat(tb);
        tb.Text = fmt switch
        {
            "money" => Formatting.Money((decimal)value),
            "percent" => $"{value:0}%",
            _ => value.ToString(fmt)
        };
    }

    // ───────────── Scale-in for dialogs / success states ─────────────
    public static void PopIn(FrameworkElement fe, int ms = 260)
    {
        if (ReduceMotion) return;
        var st = new ScaleTransform(0.94, 0.94);
        fe.RenderTransformOrigin = new Point(0.5, 0.5);
        fe.RenderTransform = st;
        var a = new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut } };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        fe.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms * 0.7)));
    }

    // ───────────── Select-all on focus for numeric inputs ─────────────
    public static readonly DependencyProperty SelectAllOnFocusProperty =
        DependencyProperty.RegisterAttached("SelectAllOnFocus", typeof(bool), typeof(Anim), new PropertyMetadata(false, OnSelectAll));
    public static bool GetSelectAllOnFocus(DependencyObject d) => (bool)d.GetValue(SelectAllOnFocusProperty);
    public static void SetSelectAllOnFocus(DependencyObject d, bool v) => d.SetValue(SelectAllOnFocusProperty, v);

    private static void OnSelectAll(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox tb || e.NewValue is not true) return;
        tb.GotKeyboardFocus += (_, _) => tb.SelectAll();
        tb.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (tb.IsKeyboardFocusWithin) return;
            args.Handled = true;
            tb.Focus();
        };
    }
}
