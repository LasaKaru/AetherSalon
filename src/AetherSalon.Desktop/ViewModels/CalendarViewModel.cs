using System.Collections.ObjectModel;
using System.Windows.Threading;
using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Controls;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Desktop.ViewModels;

/// <summary>Opens the checkout for an appointment, an existing ticket or a client.</summary>
public sealed record CheckoutRequest(Guid? AppointmentId = null, Guid? TicketId = null, Guid? ClientId = null);

public sealed partial class CalendarViewModel : PageViewModel
{
    private readonly AppointmentService _appointments;
    private readonly WaitlistService _waitlist;
    private readonly CheckoutService _checkout;
    private readonly IAppDbContextFactory _factory;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(45) };
    private readonly Dictionary<Guid, Appointment> _loaded = new();
    private List<Staff> _staff = new();
    private Branch? _branch;

    public CalendarViewModel(UiContext ui, AppointmentService appointments, WaitlistService waitlist, CheckoutService checkout, IAppDbContextFactory factory) : base(ui)
    {
        _appointments = appointments;
        _waitlist = waitlist;
        _checkout = checkout;
        _factory = factory;
        _refresh.Tick += async (_, _) => { if (Ui.Session.CurrentStaff is not null && Ui.Dialogs.Current is null) await ReloadAsync(); };
    }

    public override string Title => "Calendar";
    public override string Subtitle => DateLabel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DateLabel), nameof(Subtitle), nameof(IsToday))]
    private DateTime _date = DateTime.Today;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWeek), nameof(DateLabel), nameof(Subtitle))]
    private string _mode = "Day";

    [ObservableProperty] private Staff? _weekStaff;
    [ObservableProperty] private List<CalendarColumn> _columns = new();
    [ObservableProperty] private List<CalendarCard> _cards = new();
    [ObservableProperty] private TimeSpan _dayStart = TimeSpan.FromHours(8);
    [ObservableProperty] private TimeSpan _dayEnd = TimeSpan.FromHours(20);
    [ObservableProperty] private bool _showWaitlist = true;
    [ObservableProperty] private bool _showCancelled;
    [ObservableProperty] private int _appointmentCount;
    [ObservableProperty] private decimal _bookedValue;
    [ObservableProperty] private double _zoom = 1.9;

    public int SlotMinutes => Ui.Settings.Current.CalendarSlotMinutes;
    public bool IsWeek => Mode == "Week";
    public bool IsToday => Date.Date == DateTime.Today;
    public bool CanSeeMoney => Can(Permissions.ReportsViewAll) || Can(Permissions.For(Permissions.Modules.Reports, Permissions.Actions.View));
    public ObservableCollection<WaitlistRow> Waitlist { get; } = new();
    public ObservableCollection<Staff> StaffChoices { get; } = new();

    public string DateLabel
    {
        get
        {
            if (!IsWeek) return Date.ToString("dddd, d MMMM yyyy");
            var start = WeekStart(Date);
            return $"{start:d MMM} – {start.AddDays(6):d MMM yyyy}";
        }
    }

    private static DateTime WeekStart(DateTime d) => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    partial void OnDateChanged(DateTime value) => _ = RunAsync(ReloadAsync);
    partial void OnModeChanged(string value) => _ = RunAsync(ReloadAsync);
    partial void OnWeekStaffChanged(Staff? value) { if (IsWeek) _ = RunAsync(ReloadAsync); }
    partial void OnShowCancelledChanged(bool value) => _ = RunAsync(ReloadAsync);

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        await RunAsync(async () =>
        {
            if (parameter is Guid apptId)
            {
                var a = await _appointments.GetAsync(apptId);
                if (a is not null && a.Start.Date != Date) Date = a.Start.Date;
            }
            await LoadAsync();
        });
        _refresh.Start();

        switch (parameter)
        {
            case "new": await NewAppointment(); break;
            case "walkin": await WalkIn(); break;
            case Guid id: await Open(id); break;
            case Client c: await OpenEditorAsync(null, NextSlot(), c.PreferredStaffId, c); break;
        }
    }

    protected override async Task LoadAsync()
    {
        _staff = await _appointments.GetBookableStaffAsync();
        await using (var db = _factory.Create())
            _branch = await db.Branches.AsNoTracking().FirstOrDefaultAsync();
        StaffChoices.Clear();
        foreach (var s in _staff) StaffChoices.Add(s);
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        if (_staff.Count == 0 && _branch is null) return;
        var from = IsWeek ? WeekStart(Date) : Date.Date;
        var to = from.AddDays(IsWeek ? 7 : 1);
        var appts = await _appointments.GetRangeAsync(from, to, IsWeek ? WeekStaff?.Id : null);
        List<StaffTimeOff> offs;
        await using (var db = _factory.Create())
            offs = await db.StaffTimeOff.AsNoTracking().Where(o => !o.IsDeleted && o.Start < to && o.End > from).ToListAsync();

        _loaded.Clear();
        foreach (var a in appts) _loaded[a.Id] = a;
        var visible = appts.Where(a => ShowCancelled || a.Status != AppointmentStatus.Cancelled).ToList();

        // Visible hours: earliest opening to latest closing across the team (padded), never cropping a booking.
        var open = _branch?.OpensAt ?? TimeSpan.FromHours(9);
        var close = _branch?.ClosesAt ?? TimeSpan.FromHours(19);
        foreach (var h in _staff.SelectMany(s => s.WorkingHours).Where(h => h.IsWorking))
        {
            if (h.Start < open) open = h.Start;
            if (h.End > close) close = h.End;
        }
        foreach (var a in visible)
        {
            if (a.Start.TimeOfDay < open) open = a.Start.TimeOfDay;
            if (a.End.Date == a.Start.Date && a.End.TimeOfDay > close) close = a.End.TimeOfDay;
        }
        DayStart = TimeSpan.FromHours(Math.Max(0, Math.Floor(open.TotalHours) - 1));
        DayEnd = TimeSpan.FromHours(Math.Min(24, Math.Ceiling(close.TotalHours) + 1));

        Columns = IsWeek ? BuildWeekColumns(from, offs) : BuildDayColumns(visible, offs);
        Cards = BuildCards(visible);
        AppointmentCount = visible.Count(a => a.IsActive);
        BookedValue = visible.Where(a => a.IsActive).Sum(a => a.TotalValue);

        Waitlist.Clear();
        if (IsToday || IsWeek)
            foreach (var w in await _waitlist.GetTodayAsync()) Waitlist.Add(w);
    }

    private List<CalendarColumn> BuildDayColumns(List<Appointment> appts, List<StaffTimeOff> offs)
    {
        var day = Date.Date;
        return _staff.Select(s =>
        {
            var mine = appts.Where(a => a.IsActive && a.Items.Any(i => i.StaffId == s.Id)).ToList();
            return new CalendarColumn
            {
                Key = s.Id,
                Header = s.FullName,
                SubHeader = mine.Count == 0 ? s.Title : $"{mine.Count} appt{(mine.Count == 1 ? "" : "s")} · {Formatting.Money(mine.SelectMany(a => a.Items).Where(i => i.StaffId == s.Id).Sum(i => i.Price))}",
                Color = s.Color,
                Initials = s.Initials,
                Date = day,
                Unavailable = Unavailable(s, day, offs)
            };
        }).ToList();
    }

    private List<CalendarColumn> BuildWeekColumns(DateTime start, List<StaffTimeOff> offs)
    {
        var cols = new List<CalendarColumn>();
        for (var i = 0; i < 7; i++)
        {
            var d = start.AddDays(i);
            var count = _loaded.Values.Count(a => a.IsActive && a.Start.Date == d && (WeekStaff is null || a.Items.Any(x => x.StaffId == WeekStaff.Id)));
            cols.Add(new CalendarColumn
            {
                Key = d,
                Header = d.ToString("ddd d"),
                SubHeader = count == 0 ? (d.Date == DateTime.Today ? "Today" : "Free") : $"{count} appointment{(count == 1 ? "" : "s")}",
                Color = WeekStaff?.Color ?? ColorUtil.ToHex(StatusPalette.Color(AppointmentStatus.Confirmed)),
                Initials = d.ToString("dd"),
                Date = d,
                Unavailable = WeekStaff is null ? BranchClosed(d) : Unavailable(WeekStaff, d, offs)
            });
        }
        return cols;
    }

    private List<(DateTime, DateTime, string)> BranchClosed(DateTime day)
    {
        var list = new List<(DateTime, DateTime, string)>();
        var open = day + (_branch?.OpensAt ?? TimeSpan.FromHours(9));
        var close = day + (_branch?.ClosesAt ?? TimeSpan.FromHours(19));
        list.Add((day, open, ""));
        list.Add((close, day.AddDays(1), "Closed"));
        return list;
    }

    private static List<(DateTime, DateTime, string)> Unavailable(Staff s, DateTime day, List<StaffTimeOff> offs)
    {
        var list = new List<(DateTime, DateTime, string)>();
        var hours = s.WorkingHours.FirstOrDefault(h => h.Day == day.DayOfWeek);
        if (s.WorkingHours.Count > 0 && (hours is null || !hours.IsWorking))
            list.Add((day, day.AddDays(1), "Day off"));
        else if (hours is not null)
        {
            list.Add((day, day + hours.Start, ""));
            list.Add((day + hours.End, day.AddDays(1), "Off"));
        }
        foreach (var o in offs.Where(o => o.StaffId == s.Id))
            list.Add((o.Start < day ? day : o.Start, o.End > day.AddDays(1) ? day.AddDays(1) : o.End, string.IsNullOrWhiteSpace(o.Reason) ? "Time off" : o.Reason));
        return list;
    }

    private List<CalendarCard> BuildCards(List<Appointment> appts)
    {
        var cards = new List<CalendarCard>();
        foreach (var a in appts)
        {
            var groups = a.Items.GroupBy(i => i.StaffId);
            foreach (var g in groups)
            {
                if (IsWeek && WeekStaff is not null && g.Key != WeekStaff.Id) continue;
                var items = g.OrderBy(i => i.Start).ToList();
                var start = items.First().Start;
                var end = items.Max(i => i.End);
                var services = string.Join(", ", items.Select(i => i.Service?.Name ?? "Service"));
                var staffName = items.First().Staff?.FirstName ?? "";
                cards.Add(new CalendarCard
                {
                    AppointmentId = a.Id,
                    ColumnKey = IsWeek ? start.Date : g.Key,
                    Start = start,
                    End = end,
                    Title = a.ClientDisplayName,
                    Subtitle = IsWeek && WeekStaff is null ? $"{services} · {staffName}" : services,
                    Status = a.Status,
                    Processing = items.Where(i => i.ProcessingMinutes > 0)
                        .Select(i => (i.Start.AddMinutes(i.ProcessingOffsetMinutes), i.Start.AddMinutes(i.ProcessingOffsetMinutes + i.ProcessingMinutes))).ToList(),
                    HasAlert = !string.IsNullOrWhiteSpace(a.Client?.Allergies),
                    IsNewClient = a.Client is { VisitCount: 0 },
                    IsWalkIn = a.Source == AppointmentSource.WalkIn,
                    HasDeposit = a.DepositPaid > 0,
                    IsRecurring = a.RecurringSeriesId is not null,
                    IsLocked = a.Status is AppointmentStatus.Completed or AppointmentStatus.Cancelled or AppointmentStatus.NoShow,
                    Tooltip = $"{a.ClientDisplayName}\n{start:h:mm} – {end:h:mm tt} · {services}\n{Formatting.Money(items.Sum(i => i.Price))}" +
                              (string.IsNullOrWhiteSpace(a.Notes) ? "" : $"\n“{a.Notes}”") +
                              (string.IsNullOrWhiteSpace(a.Client?.Allergies) ? "" : $"\n⚠ {a.Client!.Allergies}")
                });
            }
        }
        return cards;
    }

    #region Navigation
    [RelayCommand] private void Previous() => Date = Date.AddDays(IsWeek ? -7 : -1);
    [RelayCommand] private void Next() => Date = Date.AddDays(IsWeek ? 7 : 1);
    [RelayCommand] private void Today() => Date = DateTime.Today;
    [RelayCommand] private Task Refresh() => RunAsync(ReloadAsync);
    [RelayCommand] private void ZoomIn() => Zoom = Math.Min(3.2, Zoom + 0.4);
    [RelayCommand] private void ZoomOut() => Zoom = Math.Max(1.1, Zoom - 0.4);
    #endregion

    #region Booking
    private DateTime NextSlot()
    {
        var now = DateTime.Now;
        var step = Math.Max(5, SlotMinutes);
        var baseTime = Date.Date == DateTime.Today ? now : Date.Date.Add(_branch?.OpensAt ?? TimeSpan.FromHours(9));
        var mins = Math.Ceiling(baseTime.TimeOfDay.TotalMinutes / step) * step;
        return baseTime.Date.AddMinutes(mins);
    }

    [RelayCommand]
    private async Task NewAppointment()
    {
        var staffId = IsWeek ? WeekStaff?.Id : null;
        await OpenEditorAsync(null, NextSlot(), staffId);
    }

    [RelayCommand]
    private async Task Slot(CalendarSlot? slot)
    {
        if (slot is null) return;
        if (!Can(Permissions.For(Permissions.Modules.Calendar, Permissions.Actions.Create))) { Ui.Toasts.Warning("You can't create bookings."); return; }
        var staffId = slot.ColumnKey is Guid g ? g : WeekStaff?.Id;
        await OpenEditorAsync(null, slot.Start, staffId);
    }

    [RelayCommand]
    private async Task Open(Guid id) => await OpenEditorAsync(id, null, null);

    private async Task OpenEditorAsync(Guid? id, DateTime? start, Guid? staffId, Client? client = null)
    {
        var editor = Ui.Get<AppointmentEditorViewModel>();
        if (!await editor.InitializeAsync(id, start, staffId)) return;
        if (client is not null) editor.Client.SetClient(client);
        await Ui.Dialogs.ShowAsync(editor);
        if (editor.CheckoutAppointmentId is { } checkoutId)
        {
            await Checkout(checkoutId);
            return;
        }
        await RunAsync(ReloadAsync);
    }

    [RelayCommand]
    private async Task Move(CalendarMove? move)
    {
        if (move is null || !_loaded.TryGetValue(move.Card.AppointmentId, out var appt)) return;
        var newStart = appt.Start + (move.NewCardStart - move.Card.Start);
        Guid? from = null, to = null;
        if (!IsWeek && move.Card.ColumnKey is Guid f && move.ToColumn is Guid t && f != t) { from = f; to = t; }

        await RunAsync(async () =>
        {
            var result = await _appointments.MoveAsync(appt.Id, newStart, from, to, force: false);
            if (!result.Saved && result.Warnings.Count > 0)
            {
                var ok = await Ui.Dialogs.ConfirmAsync("Heads up", string.Join("\n", result.Warnings.Select(w => "• " + w.Message)) + "\n\nMove anyway?", "Move anyway");
                if (ok) result = await _appointments.MoveAsync(appt.Id, newStart, from, to, force: true);
                if (ok && !result.Saved) Ui.Toasts.Warning("Double-booking is turned off for this salon.");
            }
            if (result.Saved) Ui.Toasts.Success($"Moved {appt.ClientDisplayName} to {newStart:ddd h:mm tt}");
            await ReloadAsync();
        });
    }

    [RelayCommand]
    private async Task Resize(CalendarResize? resize)
    {
        if (resize is null || !_loaded.TryGetValue(resize.Card.AppointmentId, out var appt)) return;
        var total = (int)(resize.NewCardEnd - appt.Start).TotalMinutes;
        await RunAsync(async () =>
        {
            await _appointments.ResizeAsync(appt.Id, total);
            await ReloadAsync();
        });
    }

    [RelayCommand]
    private async Task Status(CalendarStatusRequest? request)
    {
        if (request is null) return;
        await ChangeStatusAsync(request.AppointmentId, request.Status);
    }

    public async Task ChangeStatusAsync(Guid appointmentId, AppointmentStatus status)
    {
        string? reason = null;
        if (status == AppointmentStatus.Cancelled)
        {
            reason = await Ui.Dialogs.PromptAsync("Cancel appointment", "Why is this appointment being cancelled?", "", "e.g. Client unwell");
            if (reason is null) return;
        }
        Appointment? updated = null;
        await RunAsync(async () =>
        {
            updated = await _appointments.SetStatusAsync(appointmentId, status, reason);
            Ui.Toasts.Success($"{updated.ClientDisplayName}: {Converters.HumanizeConverter.Humanize(status.ToString()).ToLowerInvariant()}");
            await ReloadAsync();
        });

        if (updated is { Status: AppointmentStatus.NoShow } && Ui.Settings.Current.NoShowFeePercent > 0 && updated.ClientId is not null)
        {
            var fee = Formatting.Money(_loaded.TryGetValue(appointmentId, out var a) ? a.TotalValue * Ui.Settings.Current.NoShowFeePercent : 0);
            if (await Ui.Dialogs.ConfirmAsync("No-show fee", $"Charge the no-show fee of {fee}?", "Charge fee"))
            {
                Ticket? ticket = null;
                await RunAsync(async () => ticket = await _checkout.CreateNoShowFeeTicketAsync(appointmentId));
                if (ticket is not null) await Ui.Navigator.NavigateAsync<CheckoutViewModel>(new CheckoutRequest(TicketId: ticket.Id));
            }
        }
    }

    [RelayCommand]
    private async Task Checkout(Guid appointmentId)
    {
        var appt = _loaded.TryGetValue(appointmentId, out var a) ? a : await _appointments.GetAsync(appointmentId);
        if (appt?.TicketId is { } ticketId)
            await Ui.Navigator.NavigateAsync<CheckoutViewModel>(new CheckoutRequest(TicketId: ticketId));
        else
            await Ui.Navigator.NavigateAsync<CheckoutViewModel>(new CheckoutRequest(AppointmentId: appointmentId));
    }
    #endregion

    #region Walk-ins & waitlist
    [RelayCommand]
    private async Task WalkIn()
    {
        var dialog = Ui.Get<WalkInViewModel>();
        await dialog.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(dialog)) await RunAsync(ReloadAsync);
    }

    [RelayCommand]
    private Task Seat(WaitlistRow? row) => row is null ? Task.CompletedTask : RunAsync(async () =>
    {
        var result = await _waitlist.SeatAsync(row.Entry.Id, row.LikelyStaffId);
        Ui.Toasts.Success(result.Saved ? $"{row.Entry.DisplayName} seated with {row.LikelyStaffName}" : "Couldn't seat — check the calendar");
        await ReloadAsync();
    });

    [RelayCommand]
    private Task Notify(WaitlistRow? row) => row is null ? Task.CompletedTask : RunAsync(async () =>
    {
        await _waitlist.NotifyAsync(row.Entry.Id);
        Ui.Toasts.Success($"Texted {row.Entry.DisplayName} — chair nearly ready");
    });

    [RelayCommand]
    private Task RemoveWaiting(WaitlistRow? row) => row is null ? Task.CompletedTask : RunAsync(async () =>
    {
        await _waitlist.SetStatusAsync(row.Entry.Id, WaitlistStatus.Left);
        await ReloadAsync();
    });
    #endregion
}
