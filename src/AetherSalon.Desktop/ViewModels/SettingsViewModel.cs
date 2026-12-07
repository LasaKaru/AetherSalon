using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AetherSalon.Application.Services;
using AetherSalon.Application.Settings;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using AetherSalon.Infrastructure.Persistence;
using AetherSalon.Infrastructure.Sync;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace AetherSalon.Desktop.ViewModels;

public sealed record SettingsSection(string Key, string Title, string Icon, string Description);

public sealed partial class PermissionToggle : ObservableObject
{
    private readonly Action _changed;
    public PermissionToggle(string key, string label, string description, bool isOn, bool locked, Action changed)
    {
        Key = key; Label = label; Description = description; _isOn = isOn; IsLocked = locked; _changed = changed;
    }
    public string Key { get; }
    public string Label { get; }
    public string Description { get; }
    public bool IsLocked { get; }
    public bool IsEditable => !IsLocked;
    [ObservableProperty] private bool _isOn;
    partial void OnIsOnChanged(bool value) => _changed();
}

public sealed class ModulePermissionRow
{
    public ModulePermissionRow(string module, IReadOnlyList<PermissionToggle> actions) { Module = module; Actions = actions; }
    public string Module { get; }
    public string Label => AetherSalon.Desktop.Converters.HumanizeConverter.Humanize(Module);
    public IReadOnlyList<PermissionToggle> Actions { get; }
}

public sealed record RoleListItem(Role Role, int Members)
{
    public string Name => Role.Name;
    public string Meta => (Role.IsSystem ? "System · " : "") + (Members == 1 ? "1 member" : $"{Members} members") + $" · {(Role.IsSystem ? Permissions.All.Count : Role.Permissions.Count)} permissions";
}

public sealed record AuditRow(DateTime When, string Staff, string Action, string Entity, string Details, string Machine);

/// <summary>
/// Business-wide configuration. Edits are made on a draft and applied together with Save; appearance
/// changes preview live and revert if discarded. Roles, connections and the audit log save independently.
/// </summary>
public sealed partial class SettingsViewModel : PageViewModel
{
    private readonly AdminService _admin;
    private readonly StaffService _staff;
    private readonly DatabaseMaintenance _database;
    private readonly ISyncStatus _sync;
    private Branch? _branch;
    private bool _loading;
    private CancellationTokenSource? _auditSearchCts;

    private static readonly HashSet<string> Untracked = new()
    {
        nameof(Section), nameof(IsDirty), nameof(IsBusy), nameof(HasLoaded), nameof(ReceiptPreview), nameof(MessagePreview), nameof(LoyaltyExample),
        nameof(SelectedRole), nameof(RoleName), nameof(RoleDescription), nameof(RoleDashboard), nameof(IsRoleDirty),
        nameof(AuditFrom), nameof(AuditTo), nameof(AuditSearch), nameof(DbProvider), nameof(DbConnectionString), nameof(DbTestResult), nameof(DbTestOk),
        nameof(WebhookUrl), nameof(WebhookApiKey), nameof(IsConnectionDirty), nameof(SyncStateText), nameof(SyncDetail), nameof(SelectedMessage),
        nameof(CustomBrandHex), nameof(CurrentTemplate)
    };

    public SettingsViewModel(UiContext ui, AdminService admin, StaffService staff, DatabaseMaintenance database, ISyncStatus sync) : base(ui)
    {
        _admin = admin;
        _staff = staff;
        _database = database;
        _sync = sync;
        _sync.Changed += (_, _) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(RefreshSyncStatus);

        var all = new List<SettingsSection>
        {
            new("business", "Business", "", "Name, branch details, currency and opening hours"),
            new("appearance", "Appearance", "", "Theme, brand colour, motion and text size"),
            new("sales", "Sales & tips", "", "Tax, tip prompts, tip distribution and commission period"),
            new("loyalty", "Loyalty", "", "Points earning, redemption and birthday bonus"),
            new("calendar", "Calendar", "", "Booking grid, no-shows, cancellations and reminders"),
            new("receipts", "Receipts", "", "Receipt layout, printer and what to show"),
            new("messages", "Messages", "", "SMS / WhatsApp templates for bookings and marketing"),
            new("cash", "Cash drawer", "", "Opening float and denominations for cash up"),
        };
        if (Can(Permissions.SettingsRoles)) all.Add(new("roles", "Roles & access", "", "What each role can see and do"));
        all.Add(new("data", "Data & sync", "", "Database, backups, messaging gateway and multi-branch sync"));
        if (Can(Permissions.SettingsAuditLog)) all.Add(new("audit", "Audit log", "", "Who changed what, and when"));
        Sections = all;
        _section = all[0];
    }

    public override string Title => "Settings";
    public override string Subtitle => IsDirty ? "Unsaved changes" : Section.Description;

    public IReadOnlyList<SettingsSection> Sections { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Subtitle))] private SettingsSection _section;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Subtitle))] private bool _isDirty;

    public bool CanEdit => Can(Permissions.For(Permissions.Modules.Settings, Permissions.Actions.Edit));

    // ── Option lists ──
    public IReadOnlyList<string> Themes => ThemeService.Themes;
    public IReadOnlyList<string> BrandSwatches { get; } = ThemeService.BrandPresets.Select(p => p.Hex).ToArray();
    public IReadOnlyList<BusinessType> BusinessTypes { get; } = Enum.GetValues<BusinessType>();
    public IReadOnlyList<TipDistributionMode> TipModes { get; } = Enum.GetValues<TipDistributionMode>();
    public IReadOnlyList<string> CommissionPeriods { get; } = new[] { "Weekly", "Fortnightly", "Monthly" };
    public IReadOnlyList<int> SlotOptions { get; } = new[] { 5, 10, 15, 20, 30, 60 };
    public IReadOnlyList<string> DashboardKindOptions { get; } = new[] { DashboardKinds.Business, DashboardKinds.FrontDesk, DashboardKinds.Stylist };
    public IReadOnlyList<string> Providers { get; } = new[] { "Sqlite", "SqlServer" };
    public ObservableCollection<string> Printers { get; } = new();

    // ── Business ──
    [ObservableProperty] private string _businessName = "";
    [ObservableProperty] private string _tagline = "";
    [ObservableProperty] private string _currencySymbol = "$";
    [ObservableProperty] private string _currencyCode = "USD";
    [ObservableProperty] private string _logoPath = "";
    [ObservableProperty] private string _branchName = "";
    [ObservableProperty] private string _branchCode = "";
    [ObservableProperty] private BusinessType _businessType;
    [ObservableProperty] private string _branchAddress = "";
    [ObservableProperty] private string _branchPhone = "";
    [ObservableProperty] private string _branchEmail = "";
    [ObservableProperty] private string _taxNumber = "";
    [ObservableProperty] private string _opensAt = "09:00";
    [ObservableProperty] private string _closesAt = "19:00";

    // ── Appearance ──
    [ObservableProperty] private string _theme = "Light";
    [ObservableProperty] private string _brandColor = "#8B6FD6";
    [ObservableProperty] private string _customBrandHex = "";
    [ObservableProperty] private bool _reduceMotion;
    [ObservableProperty] private double _uiScale = 1.0;

    // ── Sales & tips ──
    [ObservableProperty] private decimal _taxPercent;
    [ObservableProperty] private bool _pricesIncludeTax;
    [ObservableProperty] private string _taxLabel = "Tax";
    [ObservableProperty] private TipDistributionMode _tipMode;
    [ObservableProperty] private decimal _tipPoolPercent;
    [ObservableProperty] private string _tipPresetsText = "";
    [ObservableProperty] private bool _tipOnPreTax;
    [ObservableProperty] private string _commissionPeriod = "Monthly";

    // ── Loyalty ──
    [ObservableProperty] private bool _loyaltyEnabled;
    [ObservableProperty] private decimal _pointsPerUnit;
    [ObservableProperty] private decimal _pointValue;
    [ObservableProperty] private int _minimumRedeem;
    [ObservableProperty] private bool _earnOnRetail;
    [ObservableProperty] private int _birthdayBonus;

    // ── Calendar ──
    [ObservableProperty] private int _slotMinutes = 15;
    [ObservableProperty] private bool _allowDoubleBooking;
    [ObservableProperty] private decimal _noShowFeePercent;
    [ObservableProperty] private int _cancellationWindowHours;
    [ObservableProperty] private int _reminderHoursBefore;
    [ObservableProperty] private bool _autoSendReminders;

    // ── Receipts ──
    [ObservableProperty] private int _receiptWidth = 42;
    [ObservableProperty] private string _receiptHeader = "";
    [ObservableProperty] private string _receiptFooter = "";
    [ObservableProperty] private bool _receiptShowStaff;
    [ObservableProperty] private bool _receiptShowLoyalty;
    [ObservableProperty] private string _printerName = "";
    [ObservableProperty] private string _receiptPreview = "";

    // ── Messages ──
    [ObservableProperty] private string _confirmationTemplate = "";
    [ObservableProperty] private string _reminderTemplate = "";
    [ObservableProperty] private string _rebookTemplate = "";
    [ObservableProperty] private string _receiptShareTemplate = "";
    [ObservableProperty] private string _selectedMessage = "Confirmation";
    [ObservableProperty] private string _messagePreview = "";
    public IReadOnlyList<string> MessageKinds { get; } = new[] { "Confirmation", "Reminder", "Rebook", "Receipt share" };
    public IReadOnlyList<string> MessageTokens { get; } = new[] { "{ClientFirstName}", "{BusinessName}", "{Date}", "{Time}", "{Staff}", "{Services}", "{Service}", "{TicketNumber}", "{Total}" };

    // ── Cash ──
    [ObservableProperty] private decimal _openingFloat;
    [ObservableProperty] private string _denominationsText = "";

    // ── Sync ──
    [ObservableProperty] private bool _syncEnabled;
    [ObservableProperty] private string _syncEndpoint = "";
    [ObservableProperty] private int _syncInterval = 60;
    [ObservableProperty] private string _syncStateText = "";
    [ObservableProperty] private string _syncDetail = "";

    // ── Connections (appsettings.user.json, restart required) ──
    [ObservableProperty] private string _dbProvider = "Sqlite";
    [ObservableProperty] private string _dbConnectionString = "";
    [ObservableProperty] private string _dbTestResult = "";
    [ObservableProperty] private bool _dbTestOk;
    [ObservableProperty] private string _webhookUrl = "";
    [ObservableProperty] private string _webhookApiKey = "";
    [ObservableProperty] private bool _isConnectionDirty;
    public string DatabaseDescription => _database.Describe();
    public bool CanBackup => _database.IsSqlite;
    public string DataFolder => Path.GetDirectoryName(DatabaseOptions.DefaultSqlitePath())!;

    // ── Roles ──
    public ObservableCollection<RoleListItem> Roles { get; } = new();
    public ObservableCollection<ModulePermissionRow> ModulePermissions { get; } = new();
    public ObservableCollection<PermissionToggle> SpecialPermissions { get; } = new();
    public IReadOnlyList<string> ActionHeaders { get; } = Permissions.CrudActions;
    [ObservableProperty] private RoleListItem? _selectedRole;
    [ObservableProperty] private string _roleName = "";
    [ObservableProperty] private string _roleDescription = "";
    [ObservableProperty] private string _roleDashboard = DashboardKinds.Business;
    [ObservableProperty] private bool _isRoleDirty;
    public bool IsSystemRole => SelectedRole?.Role.IsSystem == true;
    public int GrantedCount => ModulePermissions.Sum(m => m.Actions.Count(a => a.IsOn)) + SpecialPermissions.Count(p => p.IsOn);

    // ── Audit ──
    public ObservableCollection<AuditRow> AuditEntries { get; } = new();
    [ObservableProperty] private DateTime _auditFrom = DateTime.Today.AddDays(-7);
    [ObservableProperty] private DateTime _auditTo = DateTime.Today;
    [ObservableProperty] private string _auditSearch = "";

    public string LoyaltyExample
    {
        get
        {
            if (!LoyaltyEnabled) return "Loyalty is switched off — clients won't earn or redeem points.";
            var spend = 100m;
            var pts = (int)Math.Floor(spend * PointsPerUnit);
            var worth = pts * PointValue;
            var rate = spend == 0 ? 0 : worth / spend;
            return $"A {Money(spend)} visit earns {pts} points, worth {Money(worth)} next time ({rate:P1} back). Clients can redeem from {MinimumRedeem} points.";
        }
    }

    private string Money(decimal v) => CurrencySymbol + v.ToString("#,0.00", CultureInfo.CurrentCulture);

    // ═══════════════════════ Load ═══════════════════════

    protected override async Task LoadAsync()
    {
        RefreshSyncStatus();
        if (!IsDirty)
        {
            _branch = await _admin.GetCurrentBranchAsync();
            LoadDraft(Ui.Settings.Current, _branch);
        }
        else
        {
            PreviewAppearance();
        }
        LoadConnections();
        LoadPrinters();
        if (Can(Permissions.SettingsRoles)) await LoadRolesAsync(SelectedRole?.Role.Id);
        if (Can(Permissions.SettingsAuditLog)) await LoadAuditAsync();
    }

    private void LoadDraft(BusinessSettings s, Branch? b)
    {
        _loading = true;
        try
        {
            BusinessName = s.BusinessName; Tagline = s.Tagline; CurrencySymbol = s.CurrencySymbol; CurrencyCode = s.CurrencyCode; LogoPath = s.LogoPath;
            BranchName = b?.Name ?? ""; BranchCode = b?.Code ?? ""; BusinessType = b?.BusinessType ?? BusinessType.HairSalon;
            BranchAddress = b?.Address ?? ""; BranchPhone = b?.Phone ?? ""; BranchEmail = b?.Email ?? ""; TaxNumber = b?.TaxNumber ?? "";
            OpensAt = (b?.OpensAt ?? new TimeSpan(9, 0, 0)).ToString(@"hh\:mm"); ClosesAt = (b?.ClosesAt ?? new TimeSpan(19, 0, 0)).ToString(@"hh\:mm");

            Theme = s.Theme; BrandColor = s.BrandColor; CustomBrandHex = s.BrandColor; ReduceMotion = s.ReduceMotion; UiScale = s.UiScale <= 0 ? 1 : s.UiScale;

            TaxPercent = s.DefaultTaxRate * 100; PricesIncludeTax = s.PricesIncludeTax; TaxLabel = s.TaxLabel;
            TipMode = s.TipMode; TipPoolPercent = s.TipPoolPercent * 100; TipOnPreTax = s.TipOnPreTax; CommissionPeriod = s.CommissionPeriod;
            TipPresetsText = string.Join(", ", s.TipPresets.Select(p => (p * 100).ToString("0.##", CultureInfo.CurrentCulture)));

            LoyaltyEnabled = s.LoyaltyEnabled; PointsPerUnit = s.LoyaltyPointsPerCurrencyUnit; PointValue = s.LoyaltyPointValue;
            MinimumRedeem = s.LoyaltyMinimumRedeem; EarnOnRetail = s.LoyaltyEarnOnRetail; BirthdayBonus = s.LoyaltyBirthdayBonus;

            SlotMinutes = s.CalendarSlotMinutes; AllowDoubleBooking = s.AllowDoubleBooking; NoShowFeePercent = s.NoShowFeePercent * 100;
            CancellationWindowHours = s.CancellationWindowHours; ReminderHoursBefore = s.ReminderHoursBefore; AutoSendReminders = s.AutoSendReminders;

            ReceiptWidth = s.ReceiptWidthChars; ReceiptHeader = s.ReceiptHeader; ReceiptFooter = s.ReceiptFooter;
            ReceiptShowStaff = s.ReceiptShowStaff; ReceiptShowLoyalty = s.ReceiptShowLoyalty; PrinterName = s.PrinterName;

            ConfirmationTemplate = s.ConfirmationTemplate; ReminderTemplate = s.ReminderTemplate; RebookTemplate = s.RebookTemplate; ReceiptShareTemplate = s.ReceiptShareTemplate;

            OpeningFloat = s.DefaultOpeningFloat;
            DenominationsText = string.Join(", ", s.CashDenominations.OrderByDescending(d => d).Select(d => d.ToString("0.##", CultureInfo.CurrentCulture)));

            SyncEnabled = s.SyncEnabled; SyncEndpoint = s.SyncEndpoint; SyncInterval = s.SyncIntervalSeconds;
        }
        finally
        {
            _loading = false;
        }
        IsDirty = false;
        RefreshPreviews();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        var name = e.PropertyName ?? "";
        if (_loading || Untracked.Contains(name) || name is nameof(Subtitle) or nameof(Title) or nameof(LoyaltyExample) or nameof(GrantedCount) or nameof(IsSystemRole)) return;
        if (GetType().GetProperty(name)?.CanWrite != true) return;
        IsDirty = true;
        RefreshPreviews();
    }

    private void RefreshPreviews()
    {
        OnPropertyChanged(nameof(LoyaltyExample));
        ReceiptPreview = BuildReceiptPreview();
        MessagePreview = BuildMessagePreview();
    }

    partial void OnSelectedMessageChanged(string value)
    {
        OnPropertyChanged(nameof(CurrentTemplate));
        MessagePreview = BuildMessagePreview();
    }
    partial void OnThemeChanged(string value) => PreviewAppearance();
    partial void OnBrandColorChanged(string value) { if (!_loading) CustomBrandHex = value; PreviewAppearance(); }
    partial void OnReduceMotionChanged(bool value) => PreviewAppearance();
    partial void OnUiScaleChanged(double value) => PreviewAppearance();

    private void PreviewAppearance()
    {
        if (_loading) return;
        Ui.Theme.Apply(Theme, BrandColor, ReduceMotion, UiScale);
    }

    public override void OnNavigatedFrom()
    {
        // Keep the draft, but don't leave an unsaved look applied to the rest of the app.
        if (IsDirty) Ui.Theme.Apply(Ui.Settings.Current);
    }

    // ═══════════════════════ Previews ═══════════════════════

    private BusinessSettings BuildDraft()
    {
        var json = JsonSerializer.Serialize(Ui.Settings.Current);
        var s = JsonSerializer.Deserialize<BusinessSettings>(json) ?? new BusinessSettings();
        s.BusinessName = BusinessName.Trim(); s.Tagline = Tagline.Trim(); s.CurrencySymbol = CurrencySymbol; s.CurrencyCode = CurrencyCode.Trim().ToUpperInvariant(); s.LogoPath = LogoPath;
        s.Theme = Theme; s.BrandColor = BrandColor; s.ReduceMotion = ReduceMotion; s.UiScale = Math.Round(UiScale, 2);
        s.DefaultTaxRate = TaxPercent / 100; s.PricesIncludeTax = PricesIncludeTax; s.TaxLabel = string.IsNullOrWhiteSpace(TaxLabel) ? "Tax" : TaxLabel.Trim();
        s.TipMode = TipMode; s.TipPoolPercent = TipPoolPercent / 100; s.TipOnPreTax = TipOnPreTax; s.CommissionPeriod = CommissionPeriod;
        s.TipPresets = ParseNumbers(TipPresetsText).Select(p => p / 100).Where(p => p > 0 && p < 1).Distinct().OrderBy(p => p).ToList();
        s.LoyaltyEnabled = LoyaltyEnabled; s.LoyaltyPointsPerCurrencyUnit = PointsPerUnit; s.LoyaltyPointValue = PointValue;
        s.LoyaltyMinimumRedeem = MinimumRedeem; s.LoyaltyEarnOnRetail = EarnOnRetail; s.LoyaltyBirthdayBonus = BirthdayBonus;
        s.CalendarSlotMinutes = SlotMinutes; s.AllowDoubleBooking = AllowDoubleBooking; s.NoShowFeePercent = NoShowFeePercent / 100;
        s.CancellationWindowHours = CancellationWindowHours; s.ReminderHoursBefore = ReminderHoursBefore; s.AutoSendReminders = AutoSendReminders;
        s.ReceiptWidthChars = ReceiptWidth; s.ReceiptHeader = ReceiptHeader; s.ReceiptFooter = ReceiptFooter;
        s.ReceiptShowStaff = ReceiptShowStaff; s.ReceiptShowLoyalty = ReceiptShowLoyalty; s.PrinterName = PrinterName ?? "";
        s.ConfirmationTemplate = ConfirmationTemplate; s.ReminderTemplate = ReminderTemplate; s.RebookTemplate = RebookTemplate; s.ReceiptShareTemplate = ReceiptShareTemplate;
        s.DefaultOpeningFloat = OpeningFloat;
        s.CashDenominations = ParseNumbers(DenominationsText).Where(d => d > 0).Distinct().OrderByDescending(d => d).ToList();
        s.SyncEnabled = SyncEnabled; s.SyncEndpoint = SyncEndpoint.Trim(); s.SyncIntervalSeconds = SyncInterval;
        return s;
    }

    private static List<decimal> ParseNumbers(string text) =>
        (text ?? "").Split(new[] { ',', ';', ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => decimal.TryParse(t.TrimEnd('%'), NumberStyles.Number, CultureInfo.CurrentCulture, out var d) ? d : (decimal?)null)
            .Where(d => d is not null).Select(d => d!.Value).ToList();

    private Branch DraftBranch() => new()
    {
        Name = BranchName, Address = BranchAddress, Phone = BranchPhone, Email = BranchEmail, TaxNumber = TaxNumber, BusinessType = BusinessType, Code = BranchCode
    };

    private string BuildReceiptPreview()
    {
        try
        {
            var s = BuildDraft();
            var t = new Ticket
            {
                Number = "T-1042", OpenedAt = DateTime.Today.AddHours(15).AddMinutes(42), ClosedAt = DateTime.Today.AddHours(15).AddMinutes(48),
                PricesIncludeTax = s.PricesIncludeTax, LoyaltyPointsEarned = (int)Math.Floor(147.5m * s.LoyaltyPointsPerCurrencyUnit),
                Lines =
                {
                    new TicketLine { Description = "Balayage & toner", Type = TicketLineType.Service, Gross = 120, StaffName = "Sofia", SortOrder = 0 },
                    new TicketLine { Description = "Blow-dry finish", Type = TicketLineType.Service, Gross = 0, StaffName = "Sofia", SortOrder = 1, ClientPackageItemId = Guid.Empty },
                    new TicketLine { Description = "Repair mask 200ml", Type = TicketLineType.Product, Quantity = 1, Gross = 28, LineDiscount = 2.8m, DiscountReason = "Member 10%", SortOrder = 2 }
                }
            };
            t.Subtotal = 148; t.DiscountTotal = 2.8m;
            var net = t.Subtotal - t.DiscountTotal;
            t.TaxTotal = s.PricesIncludeTax ? Math.Round(net - net / (1 + s.DefaultTaxRate), 2) : Math.Round(net * s.DefaultTaxRate, 2);
            t.TipTotal = 20;
            t.Total = net + (s.PricesIncludeTax ? 0 : t.TaxTotal) + t.TipTotal;
            t.Payments.Add(new Payment { Method = PaymentMethod.Card, Amount = t.Total });
            var client = new Client { FirstName = "Emma", LastName = "Hart", LoyaltyPoints = 1240 };
            return ReceiptRenderer.RenderText(new ReceiptContext(t, s, DraftBranch(), client, Ui.Session.CurrentStaff?.FullName ?? "Front desk"));
        }
        catch (Exception ex)
        {
            return "Preview unavailable: " + ex.Message;
        }
    }

    private string BuildMessagePreview()
    {
        var template = SelectedMessage switch
        {
            "Reminder" => ReminderTemplate,
            "Rebook" => RebookTemplate,
            "Receipt share" => ReceiptShareTemplate,
            _ => ConfirmationTemplate
        };
        var when = DateTime.Today.AddDays(2).AddHours(14);
        var tokens = new Dictionary<string, string?>
        {
            ["ClientFirstName"] = "Emma", ["ClientName"] = "Emma Hart", ["BusinessName"] = BusinessName, ["Date"] = when.ToString("ddd d MMM"),
            ["Time"] = when.ToString("h:mm tt"), ["Staff"] = "Sofia", ["Services"] = "Balayage, Blow-dry", ["Service"] = "balayage",
            ["TicketNumber"] = "T-1042", ["Total"] = Money(169.85m), ["BranchName"] = BranchName, ["BranchPhone"] = BranchPhone
        };
        return TemplateRenderer.Render(template, tokens);
    }

    public string CurrentTemplate
    {
        get => SelectedMessage switch { "Reminder" => ReminderTemplate, "Rebook" => RebookTemplate, "Receipt share" => ReceiptShareTemplate, _ => ConfirmationTemplate };
        set
        {
            switch (SelectedMessage)
            {
                case "Reminder": ReminderTemplate = value; break;
                case "Rebook": RebookTemplate = value; break;
                case "Receipt share": ReceiptShareTemplate = value; break;
                default: ConfirmationTemplate = value; break;
            }
        }
    }


    [RelayCommand]
    private void InsertToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        CurrentTemplate = (CurrentTemplate.Length > 0 && !CurrentTemplate.EndsWith(' ') ? CurrentTemplate + " " : CurrentTemplate) + token;
        OnPropertyChanged(nameof(CurrentTemplate));
    }

    // ═══════════════════════ Save / discard ═══════════════════════

    [RelayCommand] private void PickBrand(string? hex) { if (!string.IsNullOrWhiteSpace(hex)) BrandColor = hex; }

    [RelayCommand]
    private void ApplyCustomBrand()
    {
        var hex = (CustomBrandHex ?? "").Trim();
        if (!hex.StartsWith('#')) hex = "#" + hex;
        if (hex.Length is not (7 or 9) || !hex[1..].All(Uri.IsHexDigit)) { Ui.Toasts.Warning("Enter a colour like #8B6FD6."); return; }
        BrandColor = hex.ToUpperInvariant();
    }

    [RelayCommand]
    private void BrowseLogo()
    {
        var dlg = new OpenFileDialog { Title = "Choose your logo", Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp" };
        if (dlg.ShowDialog() == true) LogoPath = dlg.FileName;
    }

    [RelayCommand] private void ClearLogo() => LogoPath = "";

    [RelayCommand]
    private async Task Save()
    {
        if (!CanEdit) { Ui.Toasts.Warning("You don't have permission to change settings."); return; }
        var errors = Validate();
        if (errors.Count > 0) { await Ui.Dialogs.AlertAsync("Check these settings", string.Join("\n", errors.Select(e => "•  " + e))); return; }

        var draft = BuildDraft();
        var changed = DescribeChanges(Ui.Settings.Current, draft);
        await RunAsync(async () =>
        {
            if (_branch is not null)
            {
                var b = DraftBranch();
                b.Id = _branch.Id;
                b.OpensAt = TimeSpan.Parse(OpensAt, CultureInfo.InvariantCulture);
                b.ClosesAt = TimeSpan.Parse(ClosesAt, CultureInfo.InvariantCulture);
                await _admin.SaveBranchAsync(b);
                _branch = await _admin.GetCurrentBranchAsync();
            }
            await _admin.SaveSettingsAsync(draft, changed.Count == 0 ? "No changes" : string.Join(", ", changed));
            Ui.Theme.Apply(draft);
            LoadDraft(Ui.Settings.Current, _branch);
            Ui.Toasts.Success("Settings saved");
        });
    }

    private List<string> Validate()
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(BusinessName)) e.Add("Business name is required.");
        if (string.IsNullOrWhiteSpace(CurrencySymbol)) e.Add("Currency symbol is required.");
        if (TaxPercent is < 0 or > 100) e.Add("Tax rate must be between 0 and 100%.");
        if (TipPoolPercent is < 0 or > 100) e.Add("Tip pool share must be between 0 and 100%.");
        if (NoShowFeePercent is < 0 or > 100) e.Add("No-show fee must be between 0 and 100%.");
        if (ParseNumbers(TipPresetsText).Any(p => p is <= 0 or >= 100)) e.Add("Tip presets must be percentages between 1 and 99.");
        if (ParseNumbers(DenominationsText).Count == 0) e.Add("Add at least one cash denomination.");
        if (PointsPerUnit < 0 || PointValue < 0 || MinimumRedeem < 0 || BirthdayBonus < 0) e.Add("Loyalty values can't be negative.");
        if (ReceiptWidth is < 24 or > 64) e.Add("Receipt width must be 24–64 characters (58mm ≈ 32, 80mm ≈ 42–48).");
        if (_branch is not null)
        {
            if (string.IsNullOrWhiteSpace(BranchName)) e.Add("Branch name is required.");
            if (!TimeSpan.TryParse(OpensAt, CultureInfo.InvariantCulture, out var open) || !TimeSpan.TryParse(ClosesAt, CultureInfo.InvariantCulture, out var close)) e.Add("Opening hours must look like 09:00.");
            else if (close <= open) e.Add("Closing time must be after opening time.");
        }
        if (SyncEnabled && !Uri.TryCreate(SyncEndpoint, UriKind.Absolute, out _)) e.Add("Enter the sync server address (https://…) or switch sync off.");
        if (SyncInterval is < 15 or > 3600) e.Add("Sync interval must be 15–3600 seconds.");
        return e;
    }

    private static List<string> DescribeChanges(BusinessSettings before, BusinessSettings after)
    {
        var list = new List<string>();
        foreach (var p in typeof(BusinessSettings).GetProperties().Where(p => p.CanRead && p.CanWrite))
        {
            var a = JsonSerializer.Serialize(p.GetValue(before));
            var b = JsonSerializer.Serialize(p.GetValue(after));
            if (a != b) list.Add(p.Name);
        }
        return list;
    }

    [RelayCommand]
    private async Task Discard()
    {
        if (!IsDirty) return;
        if (!await Ui.Dialogs.ConfirmAsync("Discard changes", "Throw away your unsaved changes?", "Discard", danger: true)) return;
        Ui.Theme.Apply(Ui.Settings.Current);
        LoadDraft(Ui.Settings.Current, _branch);
    }

    [RelayCommand]
    private async Task ResetMessages()
    {
        if (!await Ui.Dialogs.ConfirmAsync("Reset templates", "Restore the default wording for all message templates?", "Reset")) return;
        var d = new BusinessSettings();
        ConfirmationTemplate = d.ConfirmationTemplate; ReminderTemplate = d.ReminderTemplate; RebookTemplate = d.RebookTemplate; ReceiptShareTemplate = d.ReceiptShareTemplate;
        OnPropertyChanged(nameof(CurrentTemplate));
    }

    [RelayCommand]
    private async Task ResetReceipt()
    {
        if (!await Ui.Dialogs.ConfirmAsync("Reset receipt", "Restore the default receipt header and footer?", "Reset")) return;
        var d = new BusinessSettings();
        ReceiptHeader = d.ReceiptHeader; ReceiptFooter = d.ReceiptFooter; ReceiptWidth = d.ReceiptWidthChars;
    }

    private void LoadPrinters()
    {
        if (Printers.Count > 0) return;
        Printers.Add("");
        try
        {
            using var server = new System.Printing.LocalPrintServer();
            foreach (var q in server.GetPrintQueues(new[] { System.Printing.EnumeratedPrintQueueTypes.Local, System.Printing.EnumeratedPrintQueueTypes.Connections }))
                Printers.Add(q.FullName);
        }
        catch (Exception ex)
        {
            Ui.Log.LogWarning(ex, "Could not enumerate printers");
        }
        if (!string.IsNullOrEmpty(PrinterName) && !Printers.Contains(PrinterName)) Printers.Add(PrinterName);
    }

    // ═══════════════════════ Roles ═══════════════════════

    private static readonly Dictionary<string, string> SpecialDescriptions = new()
    {
        [Permissions.CheckoutDiscount] = "Apply manual discounts and promo codes at checkout",
        [Permissions.CheckoutVoid] = "Void payments and open tickets",
        [Permissions.CheckoutRefund] = "Refund completed sales",
        [Permissions.CalendarManageOthers] = "Book and move appointments in other staff columns",
        [Permissions.ClientsViewContact] = "See client phone numbers and email addresses",
        [Permissions.ClientsExport] = "Export the client list",
        [Permissions.ReportsViewAll] = "See reports for the whole team, not just their own",
        [Permissions.ReportsExport] = "Export reports to Excel, PDF or CSV",
        [Permissions.StaffViewPay] = "See hourly rates, commission and payouts",
        [Permissions.InventoryAdjust] = "Adjust stock levels and post stock takes",
        [Permissions.PurchasingPostGrn] = "Receive deliveries into stock",
        [Permissions.SettingsRoles] = "Create and edit roles (this screen)",
        [Permissions.SettingsAuditLog] = "View the audit log"
    };

    private async Task LoadRolesAsync(Guid? select)
    {
        var roles = await _staff.GetRolesAsync();
        var usage = await _admin.GetRoleUsageAsync();
        Roles.Clear();
        foreach (var r in roles.OrderByDescending(r => r.IsSystem).ThenBy(r => r.Name))
            Roles.Add(new RoleListItem(r, usage.TryGetValue(r.Id, out var n) ? n : 0));
        SelectedRole = Roles.FirstOrDefault(r => r.Role.Id == select) ?? Roles.FirstOrDefault();
    }

    partial void OnSelectedRoleChanged(RoleListItem? value)
    {
        ModulePermissions.Clear();
        SpecialPermissions.Clear();
        if (value is null) { IsRoleDirty = false; return; }
        var r = value.Role;
        var locked = r.IsSystem || !Can(Permissions.SettingsRoles);
        RoleName = r.Name; RoleDescription = r.Description; RoleDashboard = r.DashboardKind;
        foreach (var m in Permissions.CrudModules)
            ModulePermissions.Add(new ModulePermissionRow(m, Permissions.CrudActions
                .Select(a => new PermissionToggle(Permissions.For(m, a), a, "", r.Has(Permissions.For(m, a)), locked, RoleChanged)).ToList()));
        foreach (var p in Permissions.Special)
            SpecialPermissions.Add(new PermissionToggle(p, AetherSalon.Desktop.Converters.HumanizeConverter.Humanize(p.Replace(".", " · ")), SpecialDescriptions.GetValueOrDefault(p, ""), r.Has(p), locked, RoleChanged));
        IsRoleDirty = false;
        OnPropertyChanged(nameof(IsSystemRole));
        OnPropertyChanged(nameof(GrantedCount));
    }

    partial void OnRoleNameChanged(string value) => RoleChanged();
    partial void OnRoleDescriptionChanged(string value) => RoleChanged();
    partial void OnRoleDashboardChanged(string value) => RoleChanged();

    private void RoleChanged()
    {
        if (SelectedRole is null) return;
        IsRoleDirty = true;
        OnPropertyChanged(nameof(GrantedCount));
    }

    [RelayCommand]
    private void ToggleModule(ModulePermissionRow? row)
    {
        if (row is null || IsSystemRole) return;
        var on = !row.Actions.All(a => a.IsOn);
        foreach (var a in row.Actions) a.IsOn = on;
    }

    [RelayCommand]
    private void GrantAll(string? onOff)
    {
        if (IsSystemRole) return;
        var on = onOff != "none";
        foreach (var a in ModulePermissions.SelectMany(m => m.Actions).Concat(SpecialPermissions)) a.IsOn = on;
    }

    [RelayCommand]
    private async Task SaveRole()
    {
        if (SelectedRole is null || IsSystemRole) return;
        if (string.IsNullOrWhiteSpace(RoleName)) { Ui.Toasts.Warning("Give the role a name."); return; }
        if (Roles.Any(r => r != SelectedRole && r.Name.Equals(RoleName.Trim(), StringComparison.OrdinalIgnoreCase))) { Ui.Toasts.Warning("Another role already has that name."); return; }
        var role = new Role
        {
            Id = SelectedRole.Role.Id, Name = RoleName.Trim(), Description = RoleDescription.Trim(), DashboardKind = RoleDashboard,
            Permissions = ModulePermissions.SelectMany(m => m.Actions).Concat(SpecialPermissions).Where(p => p.IsOn).Select(p => p.Key).ToList()
        };
        await RunAsync(async () => { await _staff.SaveRoleAsync(role); await LoadRolesAsync(role.Id); }, $"Role “{role.Name}” saved — changes apply at next sign-in");
    }

    [RelayCommand]
    private async Task AddRole()
    {
        var name = await Ui.Dialogs.PromptAsync("New role", "What should this role be called?", "", "e.g. Junior stylist");
        if (string.IsNullOrWhiteSpace(name)) return;
        var template = SelectedRole?.Role;
        var role = new Role
        {
            Name = name.Trim(), Description = "",
            DashboardKind = template?.DashboardKind ?? DashboardKinds.Stylist,
            Permissions = new List<string> { Permissions.For(Permissions.Modules.Dashboard, Permissions.Actions.View), Permissions.For(Permissions.Modules.Calendar, Permissions.Actions.View) }
        };
        await RunAsync(async () => { await _staff.SaveRoleAsync(role); await LoadRolesAsync(role.Id); }, "Role created — tick what it can do, then save");
    }

    [RelayCommand]
    private async Task DuplicateRole()
    {
        if (SelectedRole is null) return;
        var src = SelectedRole.Role;
        var role = new Role
        {
            Name = UniqueName(src.Name + " copy"), Description = src.Description, DashboardKind = src.DashboardKind,
            Permissions = (src.IsSystem ? Permissions.All : src.Permissions).ToList()
        };
        await RunAsync(async () => { await _staff.SaveRoleAsync(role); await LoadRolesAsync(role.Id); }, $"Created “{role.Name}”");
    }

    private string UniqueName(string name)
    {
        var candidate = name;
        for (var i = 2; Roles.Any(r => r.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)); i++) candidate = $"{name} {i}";
        return candidate;
    }

    [RelayCommand]
    private async Task DeleteRole()
    {
        if (SelectedRole is null || IsSystemRole) return;
        if (!await Ui.Dialogs.ConfirmAsync("Delete role", $"Delete the role “{SelectedRole.Name}”?", "Delete", danger: true)) return;
        await RunAsync(async () => { await _admin.DeleteRoleAsync(SelectedRole.Role.Id); await LoadRolesAsync(null); }, "Role deleted");
    }

    [RelayCommand]
    private void RevertRole()
    {
        var current = SelectedRole;
        SelectedRole = null;
        SelectedRole = current;
    }

    // ═══════════════════════ Data & sync ═══════════════════════

    private void LoadConnections()
    {
        if (IsConnectionDirty) return;
        var config = Ui.Get<IConfiguration>();
        DbProvider = config["Database:Provider"] ?? "Sqlite";
        DbConnectionString = config["Database:ConnectionString"] ?? "";
        WebhookUrl = config["Messaging:WebhookUrl"] ?? "";
        WebhookApiKey = config["Messaging:ApiKey"] ?? "";
        IsConnectionDirty = false;
        DbTestResult = "";
    }

    partial void OnDbProviderChanged(string value) { IsConnectionDirty = true; DbTestResult = ""; }
    partial void OnDbConnectionStringChanged(string value) { IsConnectionDirty = true; DbTestResult = ""; }
    partial void OnWebhookUrlChanged(string value) => IsConnectionDirty = true;
    partial void OnWebhookApiKeyChanged(string value) => IsConnectionDirty = true;

    [RelayCommand]
    private async Task TestConnection()
    {
        if (DbProvider == "SqlServer" && string.IsNullOrWhiteSpace(DbConnectionString)) { DbTestOk = false; DbTestResult = "Enter a SQL Server connection string first."; return; }
        DbTestResult = "Connecting…";
        IsBusy = true;
        try
        {
            var error = await DatabaseMaintenance.TestConnectionAsync(new DatabaseOptions { Provider = DbProvider, ConnectionString = DbConnectionString });
            DbTestOk = error is null;
            DbTestResult = error is null ? "Connected successfully." : error;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task SaveConnections()
    {
        if (!CanEdit) { Ui.Toasts.Warning("You don't have permission to change settings."); return; }
        if (WebhookUrl.Length > 0 && !Uri.TryCreate(WebhookUrl, UriKind.Absolute, out _)) { Ui.Toasts.Warning("The messaging webhook must be a full https:// address."); return; }
        if (DbProvider == "SqlServer" && string.IsNullOrWhiteSpace(DbConnectionString)) { Ui.Toasts.Warning("Enter the SQL Server connection string."); return; }
        if (!await Ui.Dialogs.ConfirmAsync("Save connection settings", "Database and messaging changes take effect the next time AetherSalon starts. Switching database does not copy your data. Continue?", "Save")) return;

        await RunAsync(async () =>
        {
            var path = App.UserConfigPath;
            JsonObject root;
            try { root = File.Exists(path) ? JsonNode.Parse(await File.ReadAllTextAsync(path)) as JsonObject ?? new JsonObject() : new JsonObject(); }
            catch (JsonException) { root = new JsonObject(); }
            var db = root["Database"] as JsonObject ?? new JsonObject();
            db["Provider"] = DbProvider;
            db["ConnectionString"] = DbConnectionString.Trim();
            root["Database"] = db;
            var msg = root["Messaging"] as JsonObject ?? new JsonObject();
            msg["WebhookUrl"] = WebhookUrl.Trim();
            msg["ApiKey"] = WebhookApiKey;
            root["Messaging"] = msg;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            IsConnectionDirty = false;
        }, "Saved — restart AetherSalon to apply");
    }

    [RelayCommand]
    private async Task Backup()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Back up database", Filter = "SQLite database|*.db",
            FileName = $"aethersalon-backup-{DateTime.Now:yyyyMMdd-HHmm}.db"
        };
        if (dlg.ShowDialog() != true) return;
        await RunAsync(() => _database.BackupSqliteAsync(dlg.FileName), "Backup saved");
    }

    [RelayCommand] private void OpenDataFolder() => Formatting.OpenExternal(DataFolder);

    [RelayCommand]
    private async Task SyncNow()
    {
        if (IsDirty && (SyncEnabled != Ui.Settings.Current.SyncEnabled || SyncEndpoint.Trim() != Ui.Settings.Current.SyncEndpoint))
            Ui.Toasts.Info("Save your sync settings first — syncing with the saved settings.");
        await RunAsync(() => _sync.SyncNowAsync());
        RefreshSyncStatus();
    }

    private void RefreshSyncStatus()
    {
        SyncStateText = _sync.State switch
        {
            SyncState.Disabled => "Sync is off",
            SyncState.Idle => "Up to date",
            SyncState.Syncing => "Syncing…",
            SyncState.Offline => "Offline — will retry",
            _ => "Sync error"
        };
        var parts = new List<string>();
        if (_sync.LastSyncUtc is { } last) parts.Add("Last synced " + last.ToLocalTime().ToString("d MMM HH:mm"));
        parts.Add(_sync.PendingChanges == 1 ? "1 change waiting" : $"{_sync.PendingChanges} changes waiting");
        if (!string.IsNullOrEmpty(_sync.LastError)) parts.Add(_sync.LastError!);
        SyncDetail = string.Join(" · ", parts);
    }

    // ═══════════════════════ Audit ═══════════════════════

    partial void OnAuditFromChanged(DateTime value) => _ = RunAsync(LoadAuditAsync);
    partial void OnAuditToChanged(DateTime value) => _ = RunAsync(LoadAuditAsync);

    partial void OnAuditSearchChanged(string value)
    {
        _auditSearchCts?.Cancel();
        var cts = _auditSearchCts = new CancellationTokenSource();
        _ = Task.Delay(300, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) _ = RunAsync(LoadAuditAsync);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private async Task LoadAuditAsync()
    {
        if (!Can(Permissions.SettingsAuditLog)) return;
        var from = AuditFrom.Date.ToUniversalTime();
        var to = AuditTo.Date.AddDays(1).ToUniversalTime();
        var list = await _admin.GetAuditLogAsync(from, to, AuditSearch);
        AuditEntries.Clear();
        foreach (var a in list)
            AuditEntries.Add(new AuditRow(a.TimestampUtc.ToLocalTime(), a.StaffName, a.Action, a.EntityType, a.Details, a.Machine));
    }

    [RelayCommand] private Task RefreshAudit() => RunAsync(LoadAuditAsync);
}
