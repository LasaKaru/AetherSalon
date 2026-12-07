using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using AetherSalon.Desktop.Behaviors;

namespace AetherSalon.Desktop.Controls;

/// <summary>Content host that cross-fades and lifts new pages into view.</summary>
public sealed class TransitionContentControl : ContentControl
{
    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (newContent is null || Anim.ReduceMotion) return;
        var tt = new TranslateTransform(0, 14);
        RenderTransform = tt;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
    }
}

/// <summary>Stack of shimmering placeholder rows shown while a page loads.</summary>
public sealed class SkeletonPanel : StackPanel
{
    public static readonly DependencyProperty RowsProperty =
        DependencyProperty.Register(nameof(Rows), typeof(int), typeof(SkeletonPanel), new PropertyMetadata(6, (d, _) => ((SkeletonPanel)d).Build()));
    public static readonly DependencyProperty RowHeightProperty =
        DependencyProperty.Register(nameof(RowHeight), typeof(double), typeof(SkeletonPanel), new PropertyMetadata(44d, (d, _) => ((SkeletonPanel)d).Build()));

    public int Rows { get => (int)GetValue(RowsProperty); set => SetValue(RowsProperty, value); }
    public double RowHeight { get => (double)GetValue(RowHeightProperty); set => SetValue(RowHeightProperty, value); }

    public SkeletonPanel() => Loaded += (_, _) => Build();

    private void Build()
    {
        Children.Clear();
        var style = TryFindResource("Skeleton") as Style;
        var rnd = new Random(7);
        for (var i = 0; i < Rows; i++)
        {
            Children.Add(new Border
            {
                Style = style,
                Height = RowHeight,
                Margin = new Thickness(0, 0, rnd.Next(0, 3) * 40, 10),
                Opacity = 1 - i * 0.08
            });
        }
    }
}

/// <summary>One bar for <see cref="BarChart"/>.</summary>
public sealed record ChartPoint(string Label, double Value, string? Caption = null, bool Highlight = false);

/// <summary>
/// Lightweight animated bar chart: bars grow from the baseline with a staggered ease, the current
/// bucket is highlighted with the brand colour, and each bar shows a tooltip.
/// </summary>
public sealed class BarChart : Grid
{
    public static readonly DependencyProperty ItemsProperty =
        DependencyProperty.Register(nameof(Items), typeof(IEnumerable), typeof(BarChart), new PropertyMetadata(null, (d, e) => ((BarChart)d).OnItemsChanged(e)));
    public static readonly DependencyProperty ShowValuesProperty =
        DependencyProperty.Register(nameof(ShowValues), typeof(bool), typeof(BarChart), new PropertyMetadata(false, (d, _) => ((BarChart)d).Rebuild()));
    public static readonly DependencyProperty BarMaxWidthProperty =
        DependencyProperty.Register(nameof(BarMaxWidth), typeof(double), typeof(BarChart), new PropertyMetadata(28d));

    public IEnumerable? Items { get => (IEnumerable?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    public bool ShowValues { get => (bool)GetValue(ShowValuesProperty); set => SetValue(ShowValuesProperty, value); }
    public double BarMaxWidth { get => (double)GetValue(BarMaxWidthProperty); set => SetValue(BarMaxWidthProperty, value); }

    private bool _rebuildQueued;

    /// <summary>Tracks the collection itself too, so charts filled after they are shown still draw.</summary>
    private void OnItemsChanged(DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is System.Collections.Specialized.INotifyCollectionChanged oldC) oldC.CollectionChanged -= OnCollectionChanged;
        if (e.NewValue is System.Collections.Specialized.INotifyCollectionChanged newC) newC.CollectionChanged += OnCollectionChanged;
        Rebuild();
    }

    private void OnCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // Batch a Clear() + many Add() calls into one rebuild.
        if (_rebuildQueued) return;
        _rebuildQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => { _rebuildQueued = false; Rebuild(); });
    }

    private void Rebuild()
    {
        Children.Clear();
        ColumnDefinitions.Clear();
        RowDefinitions.Clear();
        var points = Items?.OfType<ChartPoint>().ToList() ?? new List<ChartPoint>();
        if (points.Count == 0) return;

        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var max = Math.Max(points.Max(p => p.Value), 0.0001);

        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var bar = new Border
            {
                CornerRadius = new CornerRadius(6, 6, 2, 2),
                VerticalAlignment = VerticalAlignment.Bottom,
                MaxWidth = BarMaxWidth,
                Margin = new Thickness(3, 0, 3, 0),
                MinHeight = p.Value > 0 ? 3 : 0,
                ToolTip = p.Caption ?? $"{p.Label}: {p.Value:N0}",
                RenderTransformOrigin = new Point(0.5, 1)
            };
            bar.SetResourceReference(Border.BackgroundProperty, p.Highlight ? "Brand" : "Brand.Soft");
            var ratio = p.Value / max;
            var host = new Grid();
            host.SizeChanged += (_, e) => bar.Height = Math.Max(bar.MinHeight, e.NewSize.Height * ratio * 0.92);
            host.Children.Add(bar);

            if (ShowValues && p.Value > 0)
            {
                var v = new TextBlock { Text = p.Caption ?? p.Value.ToString("N0"), FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
                v.SetResourceReference(TextBlock.ForegroundProperty, "App.TextMuted");
                host.Children.Add(v);
            }

            SetColumn(host, i);
            Children.Add(host);

            var label = new TextBlock { Text = p.Label, FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            label.SetResourceReference(TextBlock.ForegroundProperty, p.Highlight ? "App.Text" : "App.TextMuted");
            SetColumn(label, i);
            SetRow(label, 1);
            Children.Add(label);

            if (!Anim.ReduceMotion)
            {
                var st = new ScaleTransform(1, 0);
                bar.RenderTransform = st;
                st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(520))
                {
                    BeginTime = TimeSpan.FromMilliseconds(28 * i),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            }
        }
    }
}

/// <summary>Animated "payment complete" tick: the circle pops, then the check mark draws itself.</summary>
public sealed class SuccessCheck : Grid
{
    private readonly Ellipse _circle;
    private readonly Ellipse _ring;
    private readonly Path _check;

    public SuccessCheck()
    {
        Width = Height = 96;
        _ring = new Ellipse { StrokeThickness = 3, Opacity = 0 };
        _ring.SetResourceReference(Shape.StrokeProperty, "App.Success");
        _circle = new Ellipse { RenderTransformOrigin = new Point(0.5, 0.5) };
        _circle.SetResourceReference(Shape.FillProperty, "App.Success");
        _check = new Path
        {
            Data = Geometry.Parse("M 28,50 L 43,64 L 69,35"),
            Stroke = Brushes.White,
            StrokeThickness = 7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeDashArray = new DoubleCollection { 12, 12 },
            StrokeDashOffset = 12
        };
        Children.Add(_ring);
        Children.Add(_circle);
        Children.Add(_check);
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) Play(); };
    }

    public void Play()
    {
        if (Anim.ReduceMotion)
        {
            _check.StrokeDashOffset = 0;
            return;
        }
        var st = new ScaleTransform(0.2, 0.2);
        _circle.RenderTransform = st;
        var pop = new DoubleAnimation(0.2, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = new BackEase { Amplitude = 0.5, EasingMode = EasingMode.EaseOut } };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, pop);

        _check.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(380))
        {
            BeginTime = TimeSpan.FromMilliseconds(260),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });

        var ringScale = new ScaleTransform(1, 1);
        _ring.RenderTransformOrigin = new Point(0.5, 0.5);
        _ring.RenderTransform = ringScale;
        var grow = new DoubleAnimation(1, 1.45, TimeSpan.FromMilliseconds(700)) { BeginTime = TimeSpan.FromMilliseconds(200) };
        ringScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        ringScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        _ring.BeginAnimation(OpacityProperty, new DoubleAnimation(0.7, 0, TimeSpan.FromMilliseconds(700)) { BeginTime = TimeSpan.FromMilliseconds(200) });
    }
}
