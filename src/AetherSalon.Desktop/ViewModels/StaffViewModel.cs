using System.Collections.ObjectModel;
using AetherSalon.Application.Reporting;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Controls;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AetherSalon.Desktop.ViewModels;

public sealed record StaffRow(Staff Staff, bool ClockedIn, DateTime? ClockedInSince)
{
    public string RoleName => Staff.Role?.Name ?? "";
    public string PlanName => Staff.CommissionPlan?.Name ?? "No commission";
    public string ShiftText => ClockedIn && ClockedInSince is { } t ? $"On shift since {t:h:mm tt}" : "Off shift";
    public string DaysText => string.Join(" ", Staff.WorkingHours.OrderBy(h => ((int)h.Day + 6) % 7).Where(h => h.IsWorking).Select(h => h.Day.ToString()[..2]));
}

public sealed record TimesheetRow(string Name, string Color, DateTime ClockIn, DateTime? ClockOut, int BreakMinutes, double Hours)
{
    public bool IsOpen => ClockOut is null;
}

public sealed record PayoutRow(Payout Payout, string Name)
{
    public string Period => $"{Payout.PeriodStart:d MMM} – {Payout.PeriodEnd.AddDays(-1):d MMM yyyy}";
}

/// <summary>Team management: profiles, time clock, commission plans, payouts and performance.</summary>
public sealed partial class StaffViewModel : PageViewModel
{
    private readonly StaffService _staff;

    public StaffViewModel(UiContext ui, StaffService staff) : base(ui) => _staff = staff;

    public override string Title => "Team";
    public override string Subtitle => $"{Team.Count} people · {Team.Count(t => t.ClockedIn)} on shift";

    public IReadOnlyList<string> Tabs { get; } = new[] { "Team", "Performance", "Time clock", "Payouts", "Commission plans" };
    public IReadOnlyList<string> Periods { get; } = new[] { DatePresets.ThisWeek, DatePresets.LastWeek, DatePresets.ThisMonth, DatePresets.LastMonth, DatePresets.Last30Days, DatePresets.Custom };

    public ObservableCollection<StaffRow> Team { get; } = new();
    public ObservableCollection<StaffPerformance> Performance { get; } = new();
    public ObservableCollection<ChartPoint> SalesChart { get; } = new();
    public ObservableCollection<TimesheetRow> Timesheet { get; } = new();
    public ObservableCollection<PayoutRow> PayoutHistory { get; } = new();
    public ObservableCollection<CommissionPlan> Plans { get; } = new();
    public List<Staff> StaffFilter { get; private set; } = new();

    [ObservableProperty] private string _tab = "Team";
    [ObservableProperty] private string _period = DatePresets.ThisMonth;
    [ObservableProperty] private DateTime _from;
    [ObservableProperty] private DateTime _to;
    [ObservableProperty] private bool _showInactive;
    [ObservableProperty] private Staff? _filterStaff;
    [ObservableProperty] private Staff? _payoutStaff;
    [ObservableProperty] private Payout? _payoutPreview;
    [ObservableProperty] private decimal _payoutAdjustment;
    [ObservableProperty] private string _payoutNotes = "";

    public bool CanViewPay => Can(Permissions.StaffViewPay);
    public bool CanEdit => Can(Permissions.For(Permissions.Modules.Staff, Permissions.Actions.Edit));
    public bool CanCreate => Can(Permissions.For(Permissions.Modules.Staff, Permissions.Actions.Create));
    public bool IsCustomPeriod => Period == DatePresets.Custom;
    public double TotalHours => Math.Round(Timesheet.Sum(t => t.Hours), 1);
    public decimal PayoutTotal => PayoutPreview is null ? 0 :
        PayoutPreview.ServiceCommission + PayoutPreview.RetailCommission + PayoutPreview.TierTrueUp + PayoutPreview.Tips + PayoutPreview.PoolTips + PayoutPreview.HourlyPay + PayoutAdjustment;
    public bool HasPreview => PayoutPreview is not null;

    protected override async Task LoadAsync()
    {
        if (From == default) ApplyPeriod();
        await LoadTeamAsync();
        await LoadTabAsync();
    }

    partial void OnTabChanged(string value) => _ = RunAsync(LoadTabAsync);
    partial void OnShowInactiveChanged(bool value) => _ = RunAsync(LoadTeamAsync);
    partial void OnFilterStaffChanged(Staff? value) { if (Tab == "Time clock") _ = RunAsync(LoadTimesheetAsync); }
    partial void OnPayoutStaffChanged(Staff? value) { PayoutPreview = null; _ = RunAsync(LoadPayoutHistoryAsync); }
    partial void OnPayoutPreviewChanged(Payout? value) { OnPropertyChanged(nameof(PayoutTotal)); OnPropertyChanged(nameof(HasPreview)); }
    partial void OnPayoutAdjustmentChanged(decimal value) => OnPropertyChanged(nameof(PayoutTotal));

    partial void OnPeriodChanged(string value)
    {
        OnPropertyChanged(nameof(IsCustomPeriod));
        if (value != DatePresets.Custom) { ApplyPeriod(); _ = RunAsync(LoadTabAsync); }
    }

    partial void OnFromChanged(DateTime value) { if (IsCustomPeriod) _ = RunAsync(LoadTabAsync); }
    partial void OnToChanged(DateTime value) { if (IsCustomPeriod) _ = RunAsync(LoadTabAsync); }

    private void ApplyPeriod()
    {
        var (f, t) = DatePresets.Resolve(Period, Ui.Clock.Today);
        _from = f; _to = t;
        OnPropertyChanged(nameof(From));
        OnPropertyChanged(nameof(To));
    }

    private (DateTime From, DateTime To) Range => IsCustomPeriod ? (From.Date, To.Date.AddDays(1)) : (From, To);

    private async Task LoadTeamAsync()
    {
        var list = await _staff.ListAsync(ShowInactive);
        var rows = new List<StaffRow>();
        foreach (var s in list)
        {
            var open = await _staff.GetOpenShiftAsync(s.Id);
            rows.Add(new StaffRow(s, open is not null, open?.ClockInUtc.ToLocalTime()));
        }
        Team.Clear();
        foreach (var r in rows) Team.Add(r);
        StaffFilter = list.ToList();
        StaffFilter.Insert(0, new Staff { Id = Guid.Empty, DisplayName = "Everyone" });
        OnPropertyChanged(nameof(StaffFilter));
        _filterStaff = StaffFilter.FirstOrDefault(s => s.Id == FilterStaff?.Id) ?? StaffFilter[0];
        OnPropertyChanged(nameof(FilterStaff));
        var keepPayout = list.FirstOrDefault(s => s.Id == PayoutStaff?.Id);
        if (keepPayout is null) PayoutStaff = list.FirstOrDefault();
        else { _payoutStaff = keepPayout; OnPropertyChanged(nameof(PayoutStaff)); }
        OnPropertyChanged(nameof(Subtitle));
    }

    private Task LoadTabAsync() => Tab switch
    {
        "Performance" => LoadPerformanceAsync(),
        "Time clock" => LoadTimesheetAsync(),
        "Payouts" => LoadPayoutHistoryAsync(),
        "Commission plans" => LoadPlansAsync(),
        _ => Task.CompletedTask
    };

    private async Task LoadPerformanceAsync()
    {
        var (f, t) = Range;
        var perf = await _staff.GetPerformanceAsync(f, t);
        Performance.Clear();
        foreach (var p in perf.OrderByDescending(p => p.ServiceSales + p.RetailSales)) Performance.Add(p);
        SalesChart.Clear();
        var top = Performance.FirstOrDefault()?.StaffId;
        foreach (var p in Performance)
            SalesChart.Add(new ChartPoint(p.Name.Split(' ')[0], (double)(p.ServiceSales + p.RetailSales), Formatting.Money(p.ServiceSales + p.RetailSales), p.StaffId == top));
    }

    private async Task LoadTimesheetAsync()
    {
        var (f, t) = Range;
        var id = FilterStaff?.Id is { } g && g != Guid.Empty ? g : (Guid?)null;
        var entries = await _staff.GetTimesheetAsync(id, f, t);
        var names = Team.ToDictionary(r => r.Staff.Id, r => r.Staff);
        Timesheet.Clear();
        foreach (var e in entries)
        {
            names.TryGetValue(e.StaffId, out var s);
            var hours = e.ClockOutUtc is null ? Math.Max(0, (DateTime.UtcNow - e.ClockInUtc).TotalHours) : e.HoursWorked;
            Timesheet.Add(new TimesheetRow(s?.FullName ?? "Former staff", s?.Color ?? "#999999", e.ClockInUtc.ToLocalTime(), e.ClockOutUtc?.ToLocalTime(), e.BreakMinutes, Math.Round(hours, 2)));
        }
        OnPropertyChanged(nameof(TotalHours));
    }

    private async Task LoadPayoutHistoryAsync()
    {
        if (!CanViewPay) return;
        var history = await _staff.GetPayoutHistoryAsync(PayoutStaff?.Id);
        var names = Team.ToDictionary(r => r.Staff.Id, r => r.Staff.FullName);
        PayoutHistory.Clear();
        foreach (var p in history) PayoutHistory.Add(new PayoutRow(p, names.GetValueOrDefault(p.StaffId, "Former staff")));
    }

    private async Task LoadPlansAsync()
    {
        var plans = await _staff.GetPlansAsync();
        Plans.Clear();
        foreach (var p in plans) Plans.Add(p);
    }

    // ───────────── Team ─────────────

    [RelayCommand]
    private async Task AddStaff()
    {
        var editor = new StaffEditorViewModel(Ui, _staff, null);
        await editor.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(editor)) await RunAsync(LoadTeamAsync);
    }

    [RelayCommand]
    private async Task EditStaff(StaffRow? row)
    {
        if (row is null) return;
        var editor = new StaffEditorViewModel(Ui, _staff, row.Staff);
        await editor.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(editor)) await RunAsync(LoadTeamAsync);
    }

    [RelayCommand]
    private async Task ToggleClock(StaffRow? row)
    {
        if (row is null) return;
        if (row.Staff.Id != Ui.Session.CurrentStaff?.Id && !CanEdit) { Ui.Toasts.Warning("You can only clock yourself in or out."); return; }
        await RunAsync(async () =>
        {
            var entry = await _staff.ToggleClockAsync(row.Staff.Id);
            Ui.Toasts.Success(entry.ClockOutUtc is null ? $"{row.Staff.FullName} clocked in" : $"{row.Staff.FullName} clocked out · {entry.HoursWorked:0.0} h");
            await LoadTeamAsync();
            if (Tab == "Time clock") await LoadTimesheetAsync();
        });
    }

    // ───────────── Payouts ─────────────

    [RelayCommand]
    private async Task PreviewPayout()
    {
        if (PayoutStaff is null) return;
        var (f, t) = Range;
        await RunAsync(async () =>
        {
            PayoutPreview = await _staff.PreviewPayoutAsync(PayoutStaff.Id, f, t);
            PayoutAdjustment = 0;
            PayoutNotes = "";
        });
    }

    [RelayCommand]
    private async Task FinalizePayout()
    {
        if (PayoutPreview is null || PayoutStaff is null) return;
        if (!await Ui.Dialogs.ConfirmAsync("Record payout", $"Pay {PayoutStaff.FullName} {Formatting.Money(PayoutTotal)} for {PayoutPreview.PeriodStart:d MMM} – {PayoutPreview.PeriodEnd.AddDays(-1):d MMM}? Commission and tips in this period will be marked as paid.", "Record payout")) return;
        await RunAsync(async () =>
        {
            await _staff.FinalizePayoutAsync(PayoutPreview, PayoutAdjustment, PayoutNotes);
            PayoutPreview = null;
            await LoadPayoutHistoryAsync();
        }, "Payout recorded");
    }

    // ───────────── Plans ─────────────

    [RelayCommand]
    private async Task AddPlan() => await EditPlanAsync(new CommissionPlan { Name = "New plan" });

    [RelayCommand]
    private async Task EditPlan(CommissionPlan? plan) { if (plan is not null) await EditPlanAsync(plan); }

    private async Task EditPlanAsync(CommissionPlan plan)
    {
        if (!CanViewPay) { Ui.Toasts.Warning("You don't have access to pay settings."); return; }
        var editor = new CommissionPlanEditorViewModel(Ui, _staff, plan);
        await editor.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(editor)) await RunAsync(LoadPlansAsync);
    }

    [RelayCommand] private Task Refresh() => RunAsync(LoadAsync);
}

/// <summary>Editable working-hours row (one per weekday).</summary>
public sealed partial class WorkingDayRow : ObservableObject
{
    public DayOfWeek Day { get; init; }
    public string Name => Day.ToString();
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private string _start = "09:00";
    [ObservableProperty] private string _end = "18:00";
}

public sealed partial class StaffEditorViewModel : ServiceDialogViewModel
{
    private readonly StaffService _staff;
    private readonly Staff? _source;

    public StaffEditorViewModel(UiContext ui, StaffService staff, Staff? source) : base(ui)
    {
        _staff = staff;
        _source = source;
        Title = source is null ? "Add team member" : "Edit " + source.FullName;
        var s = source ?? new Staff();
        FirstName = s.FirstName; LastName = s.LastName; DisplayName = s.DisplayName; JobTitle = s.Title;
        Phone = s.Phone; Email = s.Email; Color = s.Color; HourlyRate = s.HourlyRate; IsBookable = s.IsBookable;
        IsActive = s.IsActive; BiometricEnabled = s.BiometricEnabled; SortOrder = s.SortOrder;
        foreach (var day in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday })
        {
            var h = s.WorkingHours.FirstOrDefault(w => w.Day == day);
            Days.Add(new WorkingDayRow
            {
                Day = day, IsWorking = h?.IsWorking ?? day != DayOfWeek.Sunday,
                Start = (h?.Start ?? new TimeSpan(9, 0, 0)).ToString(@"hh\:mm"), End = (h?.End ?? new TimeSpan(18, 0, 0)).ToString(@"hh\:mm")
            });
        }
    }

    public override double DialogWidth => 720;
    public bool IsNew => _source is null;
    public bool CanViewPay => Ui.Session.Has(Permissions.StaffViewPay);
    public List<Role> Roles { get; private set; } = new();
    public List<CommissionPlan> PlanOptions { get; private set; } = new();
    public IReadOnlyList<string> Swatches { get; } = ThemeService.BrandPresets.Select(p => p.Hex).Concat(new[] { "#E07A5F", "#81B29A", "#F2CC8F", "#6D597A" }).ToList();
    public ObservableCollection<WorkingDayRow> Days { get; } = new();

    [ObservableProperty] private string _firstName = "";
    [ObservableProperty] private string _lastName = "";
    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private string _jobTitle = "Stylist";
    [ObservableProperty] private string _phone = "";
    [ObservableProperty] private string _email = "";
    [ObservableProperty] private string _color = "#8B6FD6";
    [ObservableProperty] private Role? _role;
    [ObservableProperty] private CommissionPlan? _plan;
    [ObservableProperty] private decimal _hourlyRate;
    [ObservableProperty] private bool _isBookable = true;
    [ObservableProperty] private bool _isActive = true;
    [ObservableProperty] private bool _biometricEnabled;
    [ObservableProperty] private int _sortOrder;
    [ObservableProperty] private string? _newPin;

    public async Task InitializeAsync()
    {
        Roles = await _staff.GetRolesAsync();
        PlanOptions = await _staff.GetPlansAsync();
        PlanOptions.Insert(0, new CommissionPlan { Id = Guid.Empty, Name = "No commission" });
        OnPropertyChanged(nameof(Roles));
        OnPropertyChanged(nameof(PlanOptions));
        Role = Roles.FirstOrDefault(r => r.Id == _source?.RoleId) ?? Roles.FirstOrDefault(r => r.Name == "Stylist") ?? Roles.FirstOrDefault();
        Plan = PlanOptions.FirstOrDefault(p => p.Id == _source?.CommissionPlanId) ?? PlanOptions[0];
    }

    [RelayCommand] private void PickColor(string? hex) { if (!string.IsNullOrEmpty(hex)) Color = hex; }

    [RelayCommand]
    private async Task Save()
    {
        if (string.IsNullOrWhiteSpace(FirstName)) { Ui.Toasts.Warning("First name is required."); return; }
        if (Role is null) { Ui.Toasts.Warning("Choose a role."); return; }
        var hours = new List<StaffWorkingHours>();
        foreach (var d in Days)
        {
            if (!TimeSpan.TryParse(d.Start, out var start) || !TimeSpan.TryParse(d.End, out var end) || end <= start)
            {
                if (d.IsWorking) { Ui.Toasts.Warning($"Check the hours for {d.Name} (use 24h, e.g. 09:00–17:30)."); return; }
                start = new TimeSpan(9, 0, 0); end = new TimeSpan(18, 0, 0);
            }
            hours.Add(new StaffWorkingHours { Day = d.Day, Start = start, End = end, IsWorking = d.IsWorking });
        }
        var s = new Staff
        {
            Id = _source?.Id ?? Guid.NewGuid(), FirstName = FirstName.Trim(), LastName = LastName.Trim(), DisplayName = DisplayName.Trim(),
            Title = JobTitle.Trim(), Phone = Phone.Trim(), Email = Email.Trim(), Color = Color, RoleId = Role.Id,
            CommissionPlanId = Plan?.Id is { } pid && pid != Guid.Empty ? pid : null,
            HourlyRate = CanViewPay ? HourlyRate : _source?.HourlyRate ?? 0, IsBookable = IsBookable, IsActive = IsActive,
            BiometricEnabled = BiometricEnabled, SortOrder = SortOrder, PhotoPath = _source?.PhotoPath, WorkingHours = hours,
            PinHash = _source?.PinHash ?? "", PinSalt = _source?.PinSalt ?? ""
        };
        if (!CanViewPay && _source is not null) s.CommissionPlanId = _source.CommissionPlanId;
        foreach (var h in hours) h.StaffId = s.Id;
        await RunAsync(async () =>
        {
            await _staff.SaveAsync(s, NewPin);
            Ui.Toasts.Success(IsNew ? $"{s.FullName} added to the team" : "Saved");
            Close(true);
        });
    }
}

/// <summary>Editable commission rule row.</summary>
public sealed partial class CommissionRuleRow : ObservableObject
{
    private readonly CommissionPlanEditorViewModel _owner;
    public CommissionRuleRow(CommissionPlanEditorViewModel owner) => _owner = owner;

    [ObservableProperty] private CommissionScope _scope = CommissionScope.Service;
    [ObservableProperty] private TargetOption? _target;
    [ObservableProperty] private string _brand = "";
    [ObservableProperty] private CommissionValueType _valueType = CommissionValueType.Percentage;
    [ObservableProperty] private decimal _value;

    public IReadOnlyList<TargetOption> Targets => _owner.TargetsFor(Scope);
    public bool HasTargets => Scope is CommissionScope.Service or CommissionScope.ServiceCategory or CommissionScope.Product;
    public bool IsBrand => Scope == CommissionScope.ProductBrand;
    public string ValueHint => ValueType == CommissionValueType.Percentage ? "%" : Formatting.Settings.CurrencySymbol;

    partial void OnScopeChanged(CommissionScope value)
    {
        OnPropertyChanged(nameof(Targets));
        OnPropertyChanged(nameof(HasTargets));
        OnPropertyChanged(nameof(IsBrand));
        Target = Targets.FirstOrDefault();
    }

    partial void OnValueTypeChanged(CommissionValueType value) => OnPropertyChanged(nameof(ValueHint));
}

public sealed record TargetOption(Guid Id, string Name);

public sealed partial class CommissionTierRow : ObservableObject
{
    [ObservableProperty] private TierAppliesTo _appliesTo = TierAppliesTo.Services;
    [ObservableProperty] private decimal _threshold;
    [ObservableProperty] private decimal _ratePercent;
}

/// <summary>Commission plan editor: default rates, per-service / category / brand overrides and stepped or sliding tiers.</summary>
public sealed partial class CommissionPlanEditorViewModel : ServiceDialogViewModel
{
    private readonly StaffService _staff;
    private readonly CommissionPlan _plan;
    private List<TargetOption> _services = new(), _categories = new(), _products = new();

    public CommissionPlanEditorViewModel(UiContext ui, StaffService staff, CommissionPlan plan) : base(ui)
    {
        _staff = staff;
        _plan = plan;
        Title = plan.Rules.Count == 0 && plan.Tiers.Count == 0 && plan.Name == "New plan" ? "New commission plan" : "Commission plan";
        Name = plan.Name;
        ServiceRate = plan.DefaultServiceRate * 100;
        RetailRate = plan.DefaultRetailRate * 100;
        TierMode = plan.TierMode;
        DeductBackbar = plan.DeductBackbarCost;
        PayOnPackages = plan.PayOnPackageRedemptions;
    }

    public override double DialogWidth => 780;
    public Array Scopes { get; } = Enum.GetValues(typeof(CommissionScope));
    public Array ValueTypes { get; } = Enum.GetValues(typeof(CommissionValueType));
    public Array TierModes { get; } = Enum.GetValues(typeof(TierMode));
    public Array TierTargets { get; } = Enum.GetValues(typeof(TierAppliesTo));
    public ObservableCollection<CommissionRuleRow> Rules { get; } = new();
    public ObservableCollection<CommissionTierRow> Tiers { get; } = new();

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private decimal _serviceRate;
    [ObservableProperty] private decimal _retailRate;
    [ObservableProperty] private TierMode _tierMode;
    [ObservableProperty] private bool _deductBackbar;
    [ObservableProperty] private bool _payOnPackages = true;

    public bool UsesTiers => TierMode != TierMode.None;
    public string TierExplainer => TierMode switch
    {
        TierMode.Stepped => "Stepped: each sale earns the rate of the tier reached so far this period (e.g. 40% up to 5,000 then 45%).",
        TierMode.Sliding => "Sliding: once a tier is reached, the higher rate is paid back-dated on the whole period's sales (true-up at payout).",
        _ => "No tiers — default rates and the overrides above apply."
    };

    partial void OnTierModeChanged(TierMode value) { OnPropertyChanged(nameof(UsesTiers)); OnPropertyChanged(nameof(TierExplainer)); }

    public IReadOnlyList<TargetOption> TargetsFor(CommissionScope scope) => scope switch
    {
        CommissionScope.Service => _services,
        CommissionScope.ServiceCategory => _categories,
        CommissionScope.Product => _products,
        _ => Array.Empty<TargetOption>()
    };

    public async Task InitializeAsync()
    {
        _services = (await Ui.Get<CatalogService>().GetServicesAsync()).OrderBy(s => s.Name).Select(s => new TargetOption(s.Id, s.Name)).ToList();
        _categories = (await Ui.Get<CatalogService>().GetCategoriesAsync()).Select(c => new TargetOption(c.Id, c.Name)).ToList();
        _products = (await Ui.Get<InventoryService>().GetProductsAsync()).Where(p => p.IsSellable).OrderBy(p => p.Name).Select(p => new TargetOption(p.Id, $"{p.Brand} {p.Name}".Trim())).ToList();
        foreach (var r in _plan.Rules)
        {
            var row = new CommissionRuleRow(this) { Scope = r.Scope, ValueType = r.ValueType, Value = r.ValueType == CommissionValueType.Percentage ? r.Value * 100 : r.Value, Brand = r.TargetText ?? "" };
            row.Target = row.Targets.FirstOrDefault(t => t.Id == r.TargetId);
            Rules.Add(row);
        }
        foreach (var t in _plan.Tiers.OrderBy(t => t.AppliesTo).ThenBy(t => t.Threshold))
            Tiers.Add(new CommissionTierRow { AppliesTo = t.AppliesTo, Threshold = t.Threshold, RatePercent = t.Rate * 100 });
    }

    [RelayCommand]
    private void AddRule()
    {
        var row = new CommissionRuleRow(this) { Scope = CommissionScope.Service, Value = ServiceRate };
        row.Target = row.Targets.FirstOrDefault();
        Rules.Add(row);
    }

    [RelayCommand] private void RemoveRule(CommissionRuleRow? r) { if (r is not null) Rules.Remove(r); }
    [RelayCommand] private void AddTier() => Tiers.Add(new CommissionTierRow { Threshold = Tiers.Count == 0 ? 0 : Tiers.Max(t => t.Threshold) + 2500, RatePercent = ServiceRate + 5 * Tiers.Count });
    [RelayCommand] private void RemoveTier(CommissionTierRow? t) { if (t is not null) Tiers.Remove(t); }

    [RelayCommand]
    private async Task Save()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Ui.Toasts.Warning("Name the plan."); return; }
        if (ServiceRate is < 0 or > 100 || RetailRate is < 0 or > 100) { Ui.Toasts.Warning("Rates must be between 0 and 100%."); return; }
        var plan = new CommissionPlan
        {
            Id = _plan.Id, Name = Name.Trim(), DefaultServiceRate = ServiceRate / 100, DefaultRetailRate = RetailRate / 100, TierMode = TierMode,
            DeductBackbarCost = DeductBackbar, PayOnPackageRedemptions = PayOnPackages,
            Rules = Rules.Where(r => !r.HasTargets || r.Target is not null).Select(r => new CommissionRule
            {
                Scope = r.Scope, TargetId = r.HasTargets ? r.Target?.Id : null, TargetText = r.IsBrand ? r.Brand.Trim() : null,
                ValueType = r.ValueType, Value = r.ValueType == CommissionValueType.Percentage ? r.Value / 100 : r.Value
            }).ToList(),
            Tiers = UsesTiers ? Tiers.Select(t => new CommissionTier { AppliesTo = t.AppliesTo, Threshold = t.Threshold, Rate = t.RatePercent / 100 }).ToList() : new()
        };
        await RunAsync(async () =>
        {
            await _staff.SavePlanAsync(plan);
            Ui.Toasts.Success("Commission plan saved");
            Close(true);
        });
    }
}
