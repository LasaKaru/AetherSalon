using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Behaviors;
using AetherSalon.Desktop.Converters;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Desktop.Controls;

/// <summary>A resource column: a stylist (day view) or a date (week view).</summary>
public sealed class CalendarColumn
{
    public required object Key { get; init; }
    public required string Header { get; init; }
    public string SubHeader { get; init; } = "";
    public string Color { get; init; } = "#8B6FD6";
    public string Initials { get; init; } = "";
    public DateTime Date { get; init; }
    public bool IsToday => Date.Date == DateTime.Today;
    /// <summary>Time ranges the resource is unavailable (shaded).</summary>
    public List<(DateTime Start, DateTime End, string Label)> Unavailable { get; init; } = new();
}

public sealed class CalendarCard
{
    public Guid AppointmentId { get; init; }
    public required object ColumnKey { get; init; }
    public DateTime Start { get; init; }
    public DateTime End { get; init; }
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public AppointmentStatus Status { get; init; }
    public List<(DateTime Start, DateTime End)> Processing { get; init; } = new();
    public bool HasAlert { get; init; }
    public bool IsNewClient { get; init; }
    public bool IsWalkIn { get; init; }
    public bool HasDeposit { get; init; }
    public bool IsRecurring { get; init; }
    public bool IsLocked { get; init; }
    public string Tooltip { get; init; } = "";
}

public sealed record CalendarSlot(object ColumnKey, DateTime Start);
public sealed record CalendarMove(CalendarCard Card, object ToColumn, DateTime NewCardStart);
public sealed record CalendarResize(CalendarCard Card, DateTime NewCardEnd);
public sealed record CalendarStatusRequest(Guid AppointmentId, AppointmentStatus Status);

/// <summary>
/// Multi-resource appointment board: stylist columns, time ruler, live "now" line, processing-time
/// hatching, overlap lanes, drag-to-move across columns, drag-to-resize, click-to-book and a
/// status context menu. Pure code so it stays fast with hundreds of cards.
/// </summary>
public sealed class CalendarBoard : Grid
{
    private const double RulerWidth = 64;
    private const double HeaderHeight = 66;
    private static readonly Dictionary<Guid, Color> LastColors = new();

    #region Dependency properties
    public static readonly DependencyProperty ColumnsProperty = Reg(nameof(Columns), typeof(IList), null);
    public static readonly DependencyProperty CardsProperty = Reg(nameof(Cards), typeof(IList), null);
    public static readonly DependencyProperty DayStartProperty = Reg(nameof(DayStart), typeof(TimeSpan), TimeSpan.FromHours(8));
    public static readonly DependencyProperty DayEndProperty = Reg(nameof(DayEnd), typeof(TimeSpan), TimeSpan.FromHours(20));
    public static readonly DependencyProperty SlotMinutesProperty = Reg(nameof(SlotMinutes), typeof(int), 15);
    public static readonly DependencyProperty PixelsPerMinuteProperty = Reg(nameof(PixelsPerMinute), typeof(double), 1.9);

    public static readonly DependencyProperty SlotCommandProperty = Cmd(nameof(SlotCommand));
    public static readonly DependencyProperty OpenCommandProperty = Cmd(nameof(OpenCommand));
    public static readonly DependencyProperty MoveCommandProperty = Cmd(nameof(MoveCommand));
    public static readonly DependencyProperty ResizeCommandProperty = Cmd(nameof(ResizeCommand));
    public static readonly DependencyProperty StatusCommandProperty = Cmd(nameof(StatusCommand));
    public static readonly DependencyProperty CheckoutCommandProperty = Cmd(nameof(CheckoutCommand));

    private static DependencyProperty Reg(string name, Type type, object? def) =>
        DependencyProperty.Register(name, type, typeof(CalendarBoard), new PropertyMetadata(def, (d, _) => ((CalendarBoard)d).ScheduleRebuild()));
    private static DependencyProperty Cmd(string name) =>
        DependencyProperty.Register(name, typeof(ICommand), typeof(CalendarBoard), new PropertyMetadata(null));

    public IList? Columns { get => (IList?)GetValue(ColumnsProperty); set => SetValue(ColumnsProperty, value); }
    public IList? Cards { get => (IList?)GetValue(CardsProperty); set => SetValue(CardsProperty, value); }
    public TimeSpan DayStart { get => (TimeSpan)GetValue(DayStartProperty); set => SetValue(DayStartProperty, value); }
    public TimeSpan DayEnd { get => (TimeSpan)GetValue(DayEndProperty); set => SetValue(DayEndProperty, value); }
    public int SlotMinutes { get => (int)GetValue(SlotMinutesProperty); set => SetValue(SlotMinutesProperty, value); }
    public double PixelsPerMinute { get => (double)GetValue(PixelsPerMinuteProperty); set => SetValue(PixelsPerMinuteProperty, value); }
    public ICommand? SlotCommand { get => (ICommand?)GetValue(SlotCommandProperty); set => SetValue(SlotCommandProperty, value); }
    public ICommand? OpenCommand { get => (ICommand?)GetValue(OpenCommandProperty); set => SetValue(OpenCommandProperty, value); }
    public ICommand? MoveCommand { get => (ICommand?)GetValue(MoveCommandProperty); set => SetValue(MoveCommandProperty, value); }
    public ICommand? ResizeCommand { get => (ICommand?)GetValue(ResizeCommandProperty); set => SetValue(ResizeCommandProperty, value); }
    public ICommand? StatusCommand { get => (ICommand?)GetValue(StatusCommandProperty); set => SetValue(StatusCommandProperty, value); }
    public ICommand? CheckoutCommand { get => (ICommand?)GetValue(CheckoutCommandProperty); set => SetValue(CheckoutCommandProperty, value); }
    #endregion

    private readonly Grid _header = new() { Height = HeaderHeight, Margin = new Thickness(0, 0, 8, 0) };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
    private readonly Grid _body = new();
    private readonly Canvas _overlay = new() { IsHitTestVisible = false, ClipToBounds = true };
    private readonly List<(CalendarColumn Column, Canvas Canvas)> _columnCanvases = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly Border _ghost = new() { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(2), Visibility = Visibility.Collapsed };
    private readonly TextBlock _ghostText = new() { FontWeight = FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(8, 4, 8, 0) };
    private readonly Border _hover = new() { CornerRadius = new CornerRadius(6), IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly TextBlock _hoverText = new() { FontSize = 11.5, Margin = new Thickness(8, 2, 0, 0), FontWeight = FontWeights.SemiBold };
    private bool _rebuildPending;
    private bool _scrolledOnce;

    // drag state
    private CalendarCard? _pressCard;
    private FrameworkElement? _pressElement;
    private Point _pressPoint;
    private double _pressOffsetY;
    private bool _dragging;
    private bool _resizing;
    private (CalendarColumn Column, Canvas Canvas)? _dropColumn;
    private DateTime _dropStart;
    private DateTime _dropEnd;

    public CalendarBoard()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Children.Add(_header);
        SetRow(_scroll, 1);
        _scroll.Content = _body;
        Children.Add(_scroll);

        _ghost.Child = _ghostText;
        _ghost.SetResourceReference(Border.BorderBrushProperty, "Brand");
        _ghost.SetResourceReference(Border.BackgroundProperty, "Brand.Soft");
        _ghostText.SetResourceReference(TextBlock.ForegroundProperty, "App.Text");
        _hover.Child = _hoverText;
        _hover.SetResourceReference(Border.BackgroundProperty, "Brand.Softer");
        _hoverText.SetResourceReference(TextBlock.ForegroundProperty, "Brand");

        _clock.Tick += (_, _) => DrawNowLine();
        Loaded += (_, _) => { _clock.Start(); ScheduleRebuild(); };
        Unloaded += (_, _) => _clock.Stop();
    }

    private double TotalMinutes => Math.Max(60, (DayEnd - DayStart).TotalMinutes);

    private void ScheduleRebuild()
    {
        if (_rebuildPending) return;
        _rebuildPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () => { _rebuildPending = false; Rebuild(); });
    }

    private double Y(DateTime date, DateTime t) => Math.Max(0, (t - date.Date.Add(DayStart)).TotalMinutes * PixelsPerMinute);

    private void Rebuild()
    {
        var columns = Columns?.OfType<CalendarColumn>().ToList() ?? new List<CalendarColumn>();
        var cards = Cards?.OfType<CalendarCard>().ToList() ?? new List<CalendarCard>();

        _header.Children.Clear(); _header.ColumnDefinitions.Clear();
        _body.Children.Clear(); _body.ColumnDefinitions.Clear();
        _columnCanvases.Clear();
        _overlay.Children.Clear();

        var height = TotalMinutes * PixelsPerMinute;
        _body.Height = height + 12;

        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(RulerWidth) });
        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(RulerWidth) });
        foreach (var _ in columns)
        {
            _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 120 });
            _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 120 });
        }

        DrawGridLines(columns.Count, height);
        DrawRuler(height);

        for (var i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            _header.Children.Add(BuildHeader(col, i + 1));

            var canvas = new Canvas { Background = Brushes.Transparent, ClipToBounds = true, Cursor = Cursors.Cross };
            SetColumn(canvas, i + 1);
            var divider = new Border { BorderThickness = new Thickness(1, 0, 0, 0), IsHitTestVisible = false };
            divider.SetResourceReference(Border.BorderBrushProperty, "App.Border");
            SetColumn(divider, i + 1);
            _body.Children.Add(divider);
            _body.Children.Add(canvas);
            _columnCanvases.Add((col, canvas));

            foreach (var (s, e, label) in col.Unavailable)
            {
                var top = Y(col.Date, s);
                var h = Math.Min(height, Y(col.Date, e)) - top;
                if (h <= 0) continue;
                var shade = new Border { Height = h, IsHitTestVisible = false, Background = HatchBrush("App.SurfaceAlt", 0.9) };
                shade.SetResourceReference(Border.BorderBrushProperty, "App.Border");
                Canvas.SetTop(shade, top);
                if (!string.IsNullOrEmpty(label))
                {
                    var t = new TextBlock { Text = label, FontSize = 11, Margin = new Thickness(8, 6, 0, 0) };
                    t.SetResourceReference(TextBlock.ForegroundProperty, "App.TextFaint");
                    shade.Child = t;
                }
                canvas.Children.Add(shade);
                canvas.SizeChanged += (_, a) => shade.Width = a.NewSize.Width;
            }

            canvas.MouseMove += (_, e) => OnCanvasHover(col, canvas, e);
            canvas.MouseLeave += (_, _) => _hover.Visibility = Visibility.Collapsed;
            canvas.MouseLeftButtonUp += (_, e) => OnCanvasClick(col, canvas, e);

            var colCards = cards.Where(c => Equals(c.ColumnKey, col.Key)).OrderBy(c => c.Start).ThenByDescending(c => c.End).ToList();
            foreach (var (card, lane, lanes) in AssignLanes(colCards))
            {
                var el = BuildCard(card, col);
                Canvas.SetTop(el, Y(col.Date, card.Start));
                el.Height = Math.Max(22, (card.End - card.Start).TotalMinutes * PixelsPerMinute - 2);
                canvas.Children.Add(el);
                void Place(double width)
                {
                    var w = (width - 8) / lanes;
                    el.Width = Math.Max(10, w - 2);
                    Canvas.SetLeft(el, 4 + lane * w);
                }
                canvas.SizeChanged += (_, a) => Place(a.NewSize.Width);
                if (canvas.ActualWidth > 0) Place(canvas.ActualWidth);
            }
        }

        SetColumn(_overlay, 1);
        SetColumnSpan(_overlay, Math.Max(1, columns.Count));
        _body.Children.Add(_overlay);
        _hover.Visibility = Visibility.Collapsed;
        _ghost.Visibility = Visibility.Collapsed;
        _overlay.Children.Add(_hover);
        _overlay.Children.Add(_ghost);
        DrawNowLine();

        if (!_scrolledOnce && height > 0)
        {
            _scrolledOnce = true;
            var now = DateTime.Now.TimeOfDay;
            var target = now > DayStart && now < DayEnd ? (now - DayStart).TotalMinutes * PixelsPerMinute - 120 : 0;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _scroll.ScrollToVerticalOffset(Math.Max(0, target)));
        }
    }

    private static IEnumerable<(CalendarCard Card, int Lane, int Lanes)> AssignLanes(List<CalendarCard> cards)
    {
        // Group transitively overlapping cards into clusters; each cluster shares its lane count.
        var result = new List<(CalendarCard, int, int)>();
        var cluster = new List<(CalendarCard Card, int Lane)>();
        var laneEnds = new List<DateTime>();
        var clusterEnd = DateTime.MinValue;

        void Flush()
        {
            var lanes = Math.Max(1, laneEnds.Count);
            result.AddRange(cluster.Select(c => (c.Card, c.Lane, lanes)));
            cluster.Clear();
            laneEnds.Clear();
        }

        foreach (var c in cards)
        {
            if (cluster.Count > 0 && c.Start >= clusterEnd) Flush();
            var lane = laneEnds.FindIndex(end => end <= c.Start);
            if (lane < 0) { laneEnds.Add(c.End); lane = laneEnds.Count - 1; }
            else laneEnds[lane] = c.End;
            cluster.Add((c, lane));
            clusterEnd = cluster.Count == 1 || c.End > clusterEnd ? c.End : clusterEnd;
        }
        Flush();
        return result;
    }

    private UIElement BuildHeader(CalendarColumn col, int column)
    {
        var avatar = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(17), Margin = new Thickness(0, 0, 10, 0) };
        avatar.Background = new SolidColorBrush(ColorUtil.Parse(col.Color, Colors.MediumPurple));
        avatar.Child = new TextBlock
        {
            Text = string.IsNullOrEmpty(col.Initials) ? col.Header[..Math.Min(2, col.Header.Length)] : col.Initials,
            Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var name = new TextBlock { Text = col.Header, FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis };
        name.SetResourceReference(TextBlock.ForegroundProperty, col.IsToday ? "Brand" : "App.Text");
        var sub = new TextBlock { Text = col.SubHeader, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "App.TextMuted");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(name);
        text.Children.Add(sub);
        var row = new DockPanel { Margin = new Thickness(10, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(avatar, Dock.Left);
        row.Children.Add(avatar);
        row.Children.Add(text);

        var host = new Border { Child = row, BorderThickness = new Thickness(1, 0, 0, 1) };
        host.SetResourceReference(Border.BorderBrushProperty, "App.Border");
        SetColumn(host, column);
        return host;
    }

    private void DrawGridLines(int columnCount, double height)
    {
        var slot = Math.Max(5, SlotMinutes);
        for (var m = 0; m <= TotalMinutes; m += slot)
        {
            var isHour = (DayStart.TotalMinutes + m) % 60 == 0;
            var line = new Rectangle { Height = 1, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Margin = new Thickness(isHour ? 0 : RulerWidth - 8, m * PixelsPerMinute, 0, 0), Opacity = isHour ? 1 : 0.45 };
            line.SetResourceReference(Shape.FillProperty, "App.Border");
            SetColumnSpan(line, columnCount + 1);
            _body.Children.Add(line);
        }
    }

    private void DrawRuler(double height)
    {
        var ruler = new Canvas { IsHitTestVisible = false };
        for (var t = DayStart; t <= DayEnd; t = t.Add(TimeSpan.FromHours(1)))
        {
            var label = new TextBlock { Text = DateTime.Today.Add(t).ToString("h tt"), FontSize = 11, Width = RulerWidth - 12, TextAlignment = TextAlignment.Right };
            label.SetResourceReference(TextBlock.ForegroundProperty, "App.TextMuted");
            Canvas.SetTop(label, (t - DayStart).TotalMinutes * PixelsPerMinute - 7);
            ruler.Children.Add(label);
        }
        _body.Children.Add(ruler);
    }

    private void DrawNowLine()
    {
        foreach (var old in _overlay.Children.OfType<FrameworkElement>().Where(e => Equals(e.Tag, "now")).ToList())
            _overlay.Children.Remove(old);
        var now = DateTime.Now;
        if (now.TimeOfDay < DayStart || now.TimeOfDay > DayEnd) return;
        foreach (var (col, canvas) in _columnCanvases.Where(c => c.Column.IsToday))
        {
            var y = Y(col.Date, now);
            var line = new Border { Height = 2, Tag = "now", CornerRadius = new CornerRadius(1) };
            line.SetResourceReference(Border.BackgroundProperty, "App.Danger");
            var dot = new Ellipse { Width = 10, Height = 10, Tag = "now" };
            dot.SetResourceReference(Shape.FillProperty, "App.Danger");
            void Position()
            {
                if (!canvas.IsLoaded) return;
                var x = canvas.TranslatePoint(new Point(0, 0), _overlay).X;
                Canvas.SetLeft(line, x); Canvas.SetTop(line, y - 1); line.Width = canvas.ActualWidth;
                Canvas.SetLeft(dot, x - 5); Canvas.SetTop(dot, y - 5);
            }
            _overlay.Children.Add(line);
            _overlay.Children.Add(dot);
            if (canvas.IsLoaded) Position(); else canvas.Loaded += (_, _) => Position();
            canvas.SizeChanged += (_, _) => Position();
        }
    }

    private FrameworkElement BuildCard(CalendarCard card, CalendarColumn col)
    {
        var color = StatusPalette.Color(card.Status);
        var fill = new SolidColorBrush(ColorUtil.WithAlpha(color, 0x30));
        var accent = new SolidColorBrush(color);
        if (LastColors.TryGetValue(card.AppointmentId, out var previous) && previous != color && !Anim.ReduceMotion)
        {
            // Smooth status transition: fade from the previous status colour to the new one.
            fill.Color = ColorUtil.WithAlpha(previous, 0x30);
            accent.Color = previous;
            var d = TimeSpan.FromMilliseconds(600);
            fill.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(ColorUtil.WithAlpha(color, 0x30), d));
            accent.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(color, d));
        }
        LastColors[card.AppointmentId] = color;

        var root = new Grid { Cursor = card.IsLocked ? Cursors.Hand : Cursors.SizeAll, Tag = card, ToolTip = string.IsNullOrWhiteSpace(card.Tooltip) ? null : card.Tooltip };
        var bg = new Border { CornerRadius = new CornerRadius(8), Background = fill };
        var surface = new Border { CornerRadius = new CornerRadius(8), Opacity = 0.55 };
        surface.SetResourceReference(Border.BackgroundProperty, "App.Surface");
        root.Children.Add(surface);
        root.Children.Add(bg);

        foreach (var (ps, pe) in card.Processing)
        {
            var top = (ps - card.Start).TotalMinutes * PixelsPerMinute;
            var h = (pe - ps).TotalMinutes * PixelsPerMinute;
            if (h <= 0) continue;
            var hatch = new Border
            {
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(4, top, 0, 0), Height = h, CornerRadius = new CornerRadius(4),
                Background = HatchColor(color), ToolTip = "Processing — stylist is free to take another client", IsHitTestVisible = true
            };
            root.Children.Add(hatch);
        }

        root.Children.Add(new Border { Width = 4, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(8, 0, 0, 8), Background = accent });

        var stack = new StackPanel { Margin = new Thickness(11, 5, 6, 4) };
        var time = new TextBlock { Text = $"{card.Start:h:mm} – {card.End:h:mm tt}", FontSize = 10.5, Opacity = 0.85 };
        time.SetResourceReference(TextBlock.ForegroundProperty, "App.TextMuted");
        var titleRow = new DockPanel();
        var icons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(icons, Dock.Right);
        void Icon(bool show, string glyph, string tip, string brush)
        {
            if (!show) return;
            var i = new TextBlock { Text = glyph, FontSize = 11, Margin = new Thickness(4, 1, 0, 0), ToolTip = tip };
            i.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
            i.SetResourceReference(TextBlock.ForegroundProperty, brush);
            icons.Children.Add(i);
        }
        Icon(card.HasAlert, "", "Client alert / allergy on file", "App.Danger");
        Icon(card.IsNewClient, "", "First visit", "App.Warning");
        Icon(card.IsWalkIn, "", "Walk-in", "App.TextMuted");
        Icon(card.HasDeposit, "", "Deposit paid", "App.Success");
        Icon(card.IsRecurring, "", "Recurring", "App.TextMuted");
        titleRow.Children.Add(icons);
        var title = new TextBlock { Text = card.Title, FontWeight = FontWeights.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetResourceReference(TextBlock.ForegroundProperty, "App.Text");
        titleRow.Children.Add(title);
        var subtitle = new TextBlock { Text = card.Subtitle, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap, MaxHeight = 32 };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "App.TextMuted");
        var badge = new TextBlock { Text = HumanizeConverter.Humanize(card.Status.ToString()), FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = accent, Margin = new Thickness(0, 2, 0, 0) };
        stack.Children.Add(time);
        stack.Children.Add(titleRow);
        stack.Children.Add(subtitle);
        stack.Children.Add(badge);
        root.Children.Add(stack);

        if (!card.IsLocked)
        {
            var grip = new Border { Height = 7, VerticalAlignment = VerticalAlignment.Bottom, Background = Brushes.Transparent, Cursor = Cursors.SizeNS, ToolTip = "Drag to change length" };
            grip.MouseLeftButtonDown += (s, e) => BeginPress(card, root, e, resize: true);
            root.Children.Add(grip);
        }

        root.MouseLeftButtonDown += (s, e) => { if (!e.Handled) BeginPress(card, root, e, resize: false); };
        root.MouseMove += OnCardMouseMove;
        root.MouseLeftButtonUp += OnCardMouseUp;
        root.ContextMenuOpening += (_, _) => root.ContextMenu = BuildMenu(card);
        root.ContextMenu = new ContextMenu();
        root.MouseEnter += (_, _) => _hover.Visibility = Visibility.Collapsed;
        return root;
    }

    private ContextMenu BuildMenu(CalendarCard card)
    {
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Open appointment…" };
        open.Click += (_, _) => Exec(OpenCommand, card.AppointmentId);
        menu.Items.Add(open);
        if (card.Status is not (AppointmentStatus.Cancelled or AppointmentStatus.NoShow))
        {
            var checkout = new MenuItem { Header = card.Status == AppointmentStatus.Completed ? "View sale" : "Checkout" };
            checkout.Click += (_, _) => Exec(CheckoutCommand, card.AppointmentId);
            menu.Items.Add(checkout);
        }
        var next = AppointmentService.NextStatuses(card.Status);
        if (next.Count > 0) menu.Items.Add(new Separator());
        foreach (var s in next)
        {
            var item = new MenuItem { Header = "Mark " + HumanizeConverter.Humanize(s.ToString()).ToLowerInvariant() };
            var dot = new Ellipse { Width = 10, Height = 10, Fill = new SolidColorBrush(StatusPalette.Color(s)) };
            item.Icon = dot;
            item.Click += (_, _) => Exec(StatusCommand, new CalendarStatusRequest(card.AppointmentId, s));
            menu.Items.Add(item);
        }
        return menu;
    }

    private static void Exec(ICommand? cmd, object parameter)
    {
        if (cmd?.CanExecute(parameter) == true) cmd.Execute(parameter);
    }

    #region Mouse interaction
    private void BeginPress(CalendarCard card, FrameworkElement el, MouseButtonEventArgs e, bool resize)
    {
        _pressCard = card;
        _pressElement = el;
        _pressPoint = e.GetPosition(_body);
        _pressOffsetY = e.GetPosition(el).Y;
        _dragging = false;
        _resizing = resize;
        el.CaptureMouse();
        e.Handled = true;
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        if (_pressCard is null || _pressElement is null || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(_body);
        if (!_dragging)
        {
            if (Math.Abs(p.X - _pressPoint.X) < 4 && Math.Abs(p.Y - _pressPoint.Y) < 4) return;
            if (_pressCard.IsLocked) return;
            _dragging = true;
            _pressElement.Opacity = 0.45;
            _ghost.Visibility = Visibility.Visible;
        }

        var slot = Math.Max(5, SlotMinutes);
        var duration = _pressCard.End - _pressCard.Start;
        if (_resizing)
        {
            var target = _columnCanvases.FirstOrDefault(c => Equals(c.Column.Key, _pressCard.ColumnKey));
            if (target.Canvas is null) return;
            var minutes = Snap(p.Y / PixelsPerMinute, slot);
            var end = target.Column.Date.Date.Add(DayStart).AddMinutes(minutes);
            if (end <= _pressCard.Start.AddMinutes(slot)) end = _pressCard.Start.AddMinutes(slot);
            _dropColumn = target;
            _dropStart = _pressCard.Start;
            _dropEnd = end;
        }
        else
        {
            var target = _columnCanvases.FirstOrDefault(c =>
            {
                var x = c.Canvas.TranslatePoint(new Point(0, 0), _body).X;
                return p.X >= x && p.X < x + c.Canvas.ActualWidth;
            });
            if (target.Canvas is null) return;
            var minutes = Snap((p.Y - _pressOffsetY) / PixelsPerMinute, slot);
            minutes = Math.Clamp(minutes, 0, TotalMinutes - duration.TotalMinutes);
            _dropColumn = target;
            _dropStart = target.Column.Date.Date.Add(DayStart).AddMinutes(minutes);
            _dropEnd = _dropStart + duration;
        }

        var col = _dropColumn.Value;
        var left = col.Canvas.TranslatePoint(new Point(0, 0), _overlay).X;
        Canvas.SetLeft(_ghost, left + 4);
        Canvas.SetTop(_ghost, Y(col.Column.Date, _dropStart));
        _ghost.Width = Math.Max(20, col.Canvas.ActualWidth - 8);
        _ghost.Height = Math.Max(22, (_dropEnd - _dropStart).TotalMinutes * PixelsPerMinute - 2);
        _ghostText.Text = _resizing
            ? $"Ends {_dropEnd:h:mm tt} · {(int)(_dropEnd - _dropStart).TotalMinutes} min"
            : $"{_dropStart:h:mm tt} · {col.Column.Header}";
    }

    private void OnCardMouseUp(object sender, MouseButtonEventArgs e)
    {
        var card = _pressCard;
        var el = _pressElement;
        var wasDragging = _dragging;
        var wasResizing = _resizing;
        _pressCard = null;
        _pressElement = null;
        _dragging = false;
        _resizing = false;
        el?.ReleaseMouseCapture();
        _ghost.Visibility = Visibility.Collapsed;
        if (card is null) return;
        e.Handled = true;

        if (!wasDragging)
        {
            Exec(OpenCommand, card.AppointmentId);
            return;
        }
        if (el is not null) el.Opacity = 1;
        if (_dropColumn is not { } drop) return;

        if (wasResizing)
        {
            if (_dropEnd != card.End) Exec(ResizeCommand, new CalendarResize(card, _dropEnd));
        }
        else if (_dropStart != card.Start || !Equals(drop.Column.Key, card.ColumnKey))
        {
            if (!Anim.ReduceMotion && el is not null)
            {
                // Optimistic settle animation while the save runs.
                var dy = Y(drop.Column.Date, _dropStart) - Canvas.GetTop(el);
                var tt = new TranslateTransform();
                el.RenderTransform = tt;
                tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, dy, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase() });
            }
            Exec(MoveCommand, new CalendarMove(card, drop.Column.Key, _dropStart));
        }
        _dropColumn = null;
    }

    private void OnCanvasHover(CalendarColumn col, Canvas canvas, MouseEventArgs e)
    {
        if (_pressCard is not null || e.OriginalSource is not Canvas) { _hover.Visibility = Visibility.Collapsed; return; }
        var slot = Math.Max(5, SlotMinutes);
        var minutes = Math.Floor(e.GetPosition(canvas).Y / PixelsPerMinute / slot) * slot;
        var left = canvas.TranslatePoint(new Point(0, 0), _overlay).X;
        Canvas.SetLeft(_hover, left + 4);
        Canvas.SetTop(_hover, minutes * PixelsPerMinute);
        _hover.Width = Math.Max(10, canvas.ActualWidth - 8);
        _hover.Height = Math.Max(16, slot * PixelsPerMinute - 1);
        _hoverText.Text = "+ " + col.Date.Date.Add(DayStart).AddMinutes(minutes).ToString("h:mm tt");
        _hover.Visibility = Visibility.Visible;
    }

    private void OnCanvasClick(CalendarColumn col, Canvas canvas, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not Canvas) return;
        var slot = Math.Max(5, SlotMinutes);
        var minutes = Math.Floor(e.GetPosition(canvas).Y / PixelsPerMinute / slot) * slot;
        Exec(SlotCommand, new CalendarSlot(col.Key, col.Date.Date.Add(DayStart).AddMinutes(minutes)));
    }

    private static double Snap(double minutes, int slot) => Math.Round(minutes / slot) * slot;
    #endregion

    private Brush HatchBrush(string resourceKey, double opacity)
    {
        var baseColor = TryFindResource(resourceKey) is SolidColorBrush b ? b.Color : Colors.LightGray;
        var line = TryFindResource("App.Border") is SolidColorBrush lb ? lb.Color : Colors.Gray;
        return Hatch(ColorUtil.WithAlpha(baseColor, (byte)(255 * opacity)), line);
    }

    private static Brush HatchColor(Color status) => Hatch(ColorUtil.WithAlpha(status, 0x12), ColorUtil.WithAlpha(status, 0x55));

    private static Brush Hatch(Color background, Color stripe)
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(background), null, new RectangleGeometry(new Rect(0, 0, 10, 10))));
        group.Children.Add(new GeometryDrawing(null, new Pen(new SolidColorBrush(stripe), 1.4), Geometry.Parse("M 0,10 L 10,0 M -2,2 L 2,-2 M 8,12 L 12,8")));
        var brush = new DrawingBrush(group) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 10, 10), ViewportUnits = BrushMappingMode.Absolute, Stretch = Stretch.None };
        brush.Freeze();
        return brush;
    }
}
