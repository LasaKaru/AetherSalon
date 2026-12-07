using System.Collections.ObjectModel;
using System.Windows.Threading;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Controls;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AetherSalon.Desktop.ViewModels;

/// <summary>Role-aware home: business owners see money, the front desk sees flow, stylists see their own day.</summary>
public sealed partial class DashboardViewModel : PageViewModel
{
    private readonly DashboardService _dashboard;
    private readonly StaffService _staff;
    private readonly CheckoutService _checkout;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(60) };

    public DashboardViewModel(UiContext ui, DashboardService dashboard, StaffService staff, CheckoutService checkout) : base(ui)
    {
        _dashboard = dashboard;
        _staff = staff;
        _checkout = checkout;
        _refresh.Tick += async (_, _) => { if (Ui.Session.CurrentStaff is not null) await LoadQuietlyAsync(); };
    }

    public override string Title => Greeting;
    public override string Subtitle => Ui.Clock.Now.ToString("dddd, d MMMM") + " · " + Ui.Settings.Current.BusinessName;

    public string Greeting
    {
        get
        {
            var h = Ui.Clock.Now.Hour;
            var part = h < 12 ? "Good morning" : h < 17 ? "Good afternoon" : "Good evening";
            return $"{part}, {Ui.Session.CurrentStaff?.FirstName}";
        }
    }

    public string Kind => Ui.Session.CurrentRole?.DashboardKind ?? DashboardKinds.Business;
    public bool IsBusiness => Kind == DashboardKinds.Business;
    public bool IsFrontDesk => Kind == DashboardKinds.FrontDesk;
    public bool IsStylist => Kind == DashboardKinds.Stylist;
    public bool ShowMoney => IsBusiness || Can(Permissions.ReportsViewAll);

    [ObservableProperty] private DashboardSnapshot? _snapshot;
    [ObservableProperty] private StylistSnapshot? _mine;
    [ObservableProperty] private bool _clockedIn;

    public ObservableCollection<ChartPoint> Hourly { get; } = new();
    public ObservableCollection<StaffToday> StaffToday { get; } = new();
    public ObservableCollection<Appointment> Upcoming { get; } = new();
    public ObservableCollection<Client> Birthdays { get; } = new();

    public double RevenueToday => (double)(Snapshot?.RevenueToday ?? 0);
    public double AverageTicket => (double)(Snapshot?.AverageTicket ?? 0);
    public double MonthToDate => (double)(Snapshot?.MonthToDate ?? 0);
    public double Utilization => Snapshot?.UtilizationPercent ?? 0;
    public double BookedRemaining => (double)(Snapshot?.BookedValueRemaining ?? 0);
    public string RevenueTrend => Snapshot is null || Snapshot.RevenueSameDayLastWeek == 0
        ? "No sales this day last week"
        : $"{(Snapshot.RevenueChangePercent >= 0 ? "▲" : "▼")} {Math.Abs(Snapshot.RevenueChangePercent):0}% vs last {Ui.Clock.Now:dddd}";
    public bool TrendUp => (Snapshot?.RevenueChangePercent ?? 0) >= 0;

    public double MySales => (double)(Mine?.SalesToday ?? 0);
    public double MyCommissionToday => (double)(Mine?.CommissionToday ?? 0);
    public double MyTipsToday => (double)(Mine?.TipsToday ?? 0);
    public double MyCommissionPeriod => (double)(Mine?.CommissionPeriod ?? 0);
    public double MyTipsPeriod => (double)(Mine?.TipsPeriod ?? 0);

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(IsBusiness));
        OnPropertyChanged(nameof(IsFrontDesk));
        OnPropertyChanged(nameof(IsStylist));
        OnPropertyChanged(nameof(ShowMoney));
        await base.OnNavigatedToAsync(parameter);
        _refresh.Start();
    }

    protected override async Task LoadAsync() => await LoadQuietlyAsync();

    private async Task LoadQuietlyAsync()
    {
        var me = Ui.Session.CurrentStaff;
        if (me is null) { _refresh.Stop(); return; }

        if (IsStylist)
        {
            Mine = await _dashboard.GetStylistSnapshotAsync(me.Id, _checkout.CommissionPeriodStart(Ui.Clock.Now));
            ClockedIn = Mine.ClockedIn;
            Replace(Upcoming, Mine.MyDay);
        }
        else
        {
            var s = await _dashboard.GetBusinessSnapshotAsync();
            Snapshot = s;
            var nowHour = Ui.Clock.Now.Hour;
            var hours = s.Hourly.Where(h => h.Hour is >= 8 and <= 20).ToList();
            Replace(Hourly, hours.Select(h => new ChartPoint(
                h.Hour == 12 ? "12p" : h.Hour > 12 ? $"{h.Hour - 12}p" : $"{h.Hour}a",
                ShowMoney ? (double)h.Revenue : h.Appointments,
                ShowMoney ? $"{h.Hour}:00 · {Formatting.Money(h.Revenue)} · {h.Appointments} appts" : $"{h.Hour}:00 · {h.Appointments} appointments",
                h.Hour == nowHour)));
            Replace(StaffToday, s.Staff);
            Replace(Upcoming, s.NextAppointments);
            Replace(Birthdays, s.Birthdays);
            var me2 = await _staff.GetOpenShiftAsync(me.Id);
            ClockedIn = me2 is not null;
        }

        foreach (var p in new[] { nameof(RevenueToday), nameof(AverageTicket), nameof(MonthToDate), nameof(Utilization), nameof(BookedRemaining), nameof(RevenueTrend), nameof(TrendUp),
                     nameof(MySales), nameof(MyCommissionToday), nameof(MyTipsToday), nameof(MyCommissionPeriod), nameof(MyTipsPeriod), nameof(Title) })
            OnPropertyChanged(p);
        HasLoaded = true;
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    [RelayCommand]
    private Task ToggleClock() => RunAsync(async () =>
    {
        var entry = await _staff.ToggleClockAsync(Ui.Session.CurrentStaff!.Id);
        ClockedIn = entry.ClockOutUtc is null;
        Ui.Toasts.Success(ClockedIn ? "Clocked in — have a great shift!" : $"Clocked out · {entry.HoursWorked:0.0} h today");
        await LoadQuietlyAsync();
    });

    [RelayCommand] private Task NewBooking() => Ui.Navigator.NavigateAsync<CalendarViewModel>("new");
    [RelayCommand] private Task WalkIn() => Ui.Navigator.NavigateAsync<CalendarViewModel>("walkin");
    [RelayCommand] private Task OpenCalendar() => Ui.Navigator.NavigateAsync<CalendarViewModel>();
    [RelayCommand] private Task NewSale() => Ui.Navigator.NavigateAsync<CheckoutViewModel>();
    [RelayCommand] private Task OpenInventory() => Ui.Navigator.NavigateAsync<InventoryViewModel>("lowstock");
    [RelayCommand] private Task OpenAppointment(Appointment? a) => a is null ? Task.CompletedTask : Ui.Navigator.NavigateAsync<CalendarViewModel>(a.Id);
    [RelayCommand] private Task OpenClient(Client? c) => c is null ? Task.CompletedTask : Ui.Navigator.NavigateAsync<ClientsViewModel>(c.Id);
    [RelayCommand] private Task Refresh() => RunAsync(LoadQuietlyAsync);
}
