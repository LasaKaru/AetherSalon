using System.Collections.ObjectModel;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AetherSalon.Desktop.ViewModels;

public sealed record PackageCard(Package Package, decimal ValueAtList)
{
    public decimal Saving => Math.Max(0, ValueAtList - Package.Price);
    public string ItemsText => string.Join(" · ", Package.Items.Select(i => $"{i.Quantity}× {i.Service?.Name}"));
}

public sealed record MemberRow(ClientMembership Membership, Client Client)
{
    public bool IsDue => Membership.NextBillingDate.Date <= DateTime.Today;
}

public sealed partial class CampaignRow : ObservableObject
{
    public CampaignRow(Client c) { Client = c; IsSelected = true; }
    public Client Client { get; }
    public string LastVisitText => Client.LastVisit is { } d ? $"{(DateTime.Today - d.Date).Days} days ago" : "";
    [ObservableProperty] private bool _isSelected;
}

/// <summary>Packages, memberships, gift cards, promo codes and win-back campaigns.</summary>
public sealed partial class MarketingViewModel : PageViewModel
{
    private readonly MarketingService _marketing;
    private readonly NotificationService _notifications;
    private readonly CatalogService _catalog;

    public MarketingViewModel(UiContext ui, MarketingService marketing, NotificationService notifications, CatalogService catalog) : base(ui)
    {
        _marketing = marketing;
        _notifications = notifications;
        _catalog = catalog;
        CampaignMessage = ui.Settings.Current.RebookTemplate;
    }

    public override string Title => "Marketing";
    public override string Subtitle => $"{Members.Count} members · {GiftCards.Count(g => g.Status == GiftCardStatus.Active)} live gift cards";

    public IReadOnlyList<string> Tabs { get; } = new[] { "Win-back", "Packages", "Memberships", "Gift cards", "Promotions" };

    public ObservableCollection<PackageCard> Packages { get; } = new();
    public ObservableCollection<MembershipPlan> Plans { get; } = new();
    public ObservableCollection<MemberRow> Members { get; } = new();
    public ObservableCollection<GiftCard> GiftCards { get; } = new();
    public ObservableCollection<Promotion> Promotions { get; } = new();
    public ObservableCollection<CampaignRow> Campaign { get; } = new();

    [ObservableProperty] private string _tab = "Win-back";
    [ObservableProperty] private string _giftSearch = "";
    [ObservableProperty] private string _campaignMessage = "";
    [ObservableProperty] private int _overdueDays = 14;
    [ObservableProperty] private bool _showInactive;

    public bool CanEdit => Can(Permissions.For(Permissions.Modules.Marketing, Permissions.Actions.Edit));
    public decimal MembershipMonthlyRevenue => Members.Sum(m => (m.Membership.Plan?.Fee ?? 0) / Math.Max(1, m.Membership.Plan?.BillingIntervalMonths ?? 1));
    public decimal GiftCardLiability => GiftCards.Where(g => g.Status == GiftCardStatus.Active).Sum(g => g.Balance);
    public int SelectedCampaignCount => Campaign.Count(c => c.IsSelected);
    public decimal CampaignValue => Campaign.Where(c => c.IsSelected).Sum(c => c.Client.VisitCount == 0 ? 0 : c.Client.LifetimeSpend / c.Client.VisitCount);
    public string CampaignPreview => Campaign.FirstOrDefault()?.Client is { } c ? Render(c) : Render(new Client { FirstName = "Alex" });

    protected override async Task LoadAsync()
    {
        await LoadPackagesAsync();
        await LoadPlansAsync();
        await LoadGiftCardsAsync();
        var promos = await _marketing.GetPromotionsAsync();
        Promotions.Clear();
        foreach (var p in promos) Promotions.Add(p);
        await LoadCampaignAsync();
        OnPropertyChanged(nameof(Subtitle));
    }

    partial void OnGiftSearchChanged(string value) => _ = RunAsync(LoadGiftCardsAsync);
    partial void OnOverdueDaysChanged(int value) => _ = RunAsync(LoadCampaignAsync);
    partial void OnShowInactiveChanged(bool value) => _ = RunAsync(async () => { await LoadPackagesAsync(); await LoadPlansAsync(); });
    partial void OnCampaignMessageChanged(string value) => OnPropertyChanged(nameof(CampaignPreview));

    private async Task LoadPackagesAsync()
    {
        var list = await _marketing.GetPackagesAsync(!ShowInactive);
        Packages.Clear();
        foreach (var p in list) Packages.Add(new PackageCard(p, p.Items.Sum(i => i.Quantity * (i.Service?.Price ?? 0))));
    }

    private async Task LoadPlansAsync()
    {
        var plans = await _marketing.GetMembershipPlansAsync(!ShowInactive);
        Plans.Clear();
        foreach (var p in plans) Plans.Add(p);
        var members = await _marketing.GetActiveMembersAsync();
        Members.Clear();
        foreach (var (m, c) in members.OrderBy(x => x.Membership.NextBillingDate)) Members.Add(new MemberRow(m, c));
        OnPropertyChanged(nameof(MembershipMonthlyRevenue));
    }

    private async Task LoadGiftCardsAsync()
    {
        var cards = await _marketing.GetGiftCardsAsync(GiftSearch);
        GiftCards.Clear();
        foreach (var g in cards) GiftCards.Add(g);
        OnPropertyChanged(nameof(GiftCardLiability));
    }

    private async Task LoadCampaignAsync()
    {
        var list = await _notifications.GetRebookCandidatesAsync(OverdueDays);
        foreach (var c in Campaign) c.PropertyChanged -= CampaignChanged;
        Campaign.Clear();
        foreach (var c in list)
        {
            var row = new CampaignRow(c);
            row.PropertyChanged += CampaignChanged;
            Campaign.Add(row);
        }
        CampaignChanged(null, new System.ComponentModel.PropertyChangedEventArgs(null));
        OnPropertyChanged(nameof(CampaignPreview));
    }

    private void CampaignChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(SelectedCampaignCount));
        OnPropertyChanged(nameof(CampaignValue));
    }

    private string Render(Client c) => TemplateRenderer.Render(CampaignMessage, new Dictionary<string, string?>
    {
        ["ClientFirstName"] = c.FirstName, ["ClientName"] = c.FullName, ["Service"] = "visit",
        ["BusinessName"] = Ui.Settings.Current.BusinessName, ["Points"] = c.LoyaltyPoints.ToString()
    });

    // ───────────── Win-back ─────────────

    [RelayCommand]
    private void ToggleAllCampaign()
    {
        var all = Campaign.All(c => c.IsSelected);
        foreach (var c in Campaign) c.IsSelected = !all;
    }

    [RelayCommand]
    private async Task SendCampaign()
    {
        var targets = Campaign.Where(c => c.IsSelected).ToList();
        if (targets.Count == 0) { Ui.Toasts.Warning("Tick at least one client."); return; }
        if (!await Ui.Dialogs.ConfirmAsync("Send messages", $"Send the win-back message to {targets.Count} client{(targets.Count == 1 ? "" : "s")} by their preferred channel?", "Send")) return;
        await RunAsync(async () =>
        {
            int sent = 0, failed = 0;
            foreach (var row in targets)
            {
                if (await _notifications.SendToClientAsync(row.Client, "We miss you", Render(row.Client), null, "WinBack")) sent++;
                else failed++;
            }
            Ui.Toasts.Success($"{sent} sent" + (failed > 0 ? $", {failed} couldn't be delivered (check contact details / messaging setup)" : ""));
            foreach (var row in targets) row.IsSelected = false;
        });
    }

    [RelayCommand]
    private void WhatsApp(CampaignRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.Client.Phone) || row.Client.Phone.Contains('•')) { Ui.Toasts.Warning("No phone number available."); return; }
        Formatting.OpenExternal(NotificationService.WhatsAppLink(row.Client.Phone, Render(row.Client)));
    }

    [RelayCommand] private Task BookClient(CampaignRow? row) => row is null ? Task.CompletedTask : Ui.Navigator.NavigateAsync<CalendarViewModel>(row.Client);
    [RelayCommand] private Task OpenClient(CampaignRow? row) => row is null ? Task.CompletedTask : Ui.Navigator.NavigateAsync<ClientsViewModel>(row.Client.Id);

    // ───────────── Packages ─────────────

    [RelayCommand] private Task NewPackage() => EditPackageAsync(new Package { Name = "", ValidityDays = 365 }, true);
    [RelayCommand] private Task EditPackage(PackageCard? card) => card is null ? Task.CompletedTask : EditPackageAsync(card.Package, false);

    private async Task EditPackageAsync(Package p, bool isNew)
    {
        var editor = new PackageEditorViewModel(Ui, _marketing, _catalog, p, isNew);
        await editor.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(editor)) await RunAsync(LoadPackagesAsync);
    }

    // ───────────── Memberships ─────────────

    [RelayCommand] private Task NewPlan() => EditPlanAsync(new MembershipPlan { Name = "", Fee = 0, BillingIntervalMonths = 1 }, true);
    [RelayCommand] private Task EditPlan(MembershipPlan? p) => p is null ? Task.CompletedTask : EditPlanAsync(p, false);

    private async Task EditPlanAsync(MembershipPlan p, bool isNew)
    {
        var editor = new MembershipPlanEditorViewModel(Ui, _marketing, _catalog, p, isNew);
        await editor.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(editor)) await RunAsync(LoadPlansAsync);
    }

    [RelayCommand]
    private async Task RunRenewals() => await RunAsync(async () =>
    {
        var renewed = await _marketing.RunMembershipRenewalsAsync();
        await LoadPlansAsync();
        Ui.Toasts.Success(renewed.Count == 0 ? "No memberships due today" : $"{renewed.Count} memberships renewed — credits refreshed");
    });

    [RelayCommand]
    private async Task PauseMember(MemberRow? row)
    {
        if (row is null) return;
        await RunAsync(async () => { await _marketing.SetMembershipStatusAsync(row.Membership.Id, MembershipStatus.Paused); await LoadPlansAsync(); }, $"{row.Client.FirstName}'s membership paused");
    }

    [RelayCommand]
    private async Task CancelMember(MemberRow? row)
    {
        if (row is null) return;
        if (!await Ui.Dialogs.ConfirmAsync("Cancel membership", $"Cancel {row.Client.FullName}'s {row.Membership.Plan?.Name} membership?", "Cancel membership", danger: true)) return;
        await RunAsync(async () => { await _marketing.SetMembershipStatusAsync(row.Membership.Id, MembershipStatus.Cancelled); await LoadPlansAsync(); }, "Membership cancelled");
    }


    // ───────────── Gift cards ─────────────

    [RelayCommand]
    private async Task IssueGiftCard()
    {
        var valueText = await Ui.Dialogs.PromptAsync("Complimentary gift card", "Value of the card (sold cards are issued from Checkout).", "", "e.g. 50");
        if (string.IsNullOrWhiteSpace(valueText)) return;
        if (!decimal.TryParse(valueText, out var value) || value <= 0) { Ui.Toasts.Warning("Enter a valid amount."); return; }
        var recipient = await Ui.Dialogs.PromptAsync("Recipient", "Who is it for?", "", "Name") ?? "";
        var reason = await Ui.Dialogs.PromptAsync("Reason", "Why is it being issued?", "", "e.g. Service recovery, raffle prize") ?? "";
        await RunAsync(async () =>
        {
            var card = await _marketing.IssueComplimentaryAsync(value, recipient, reason);
            await LoadGiftCardsAsync();
            await Ui.Dialogs.AlertAsync("Gift card issued", $"Code {card.Code}\nValue {Formatting.Money(card.Balance)}" + (card.ExpiresOn is { } e ? $"\nExpires {e:d MMM yyyy}" : ""));
        });
    }

    [RelayCommand]
    private async Task ViewGiftCard(GiftCard? card)
    {
        if (card is null) return;
        var full = await _marketing.GetGiftCardAsync(card.Code);
        if (full is null) return;
        var lines = string.Join("\n", full.Transactions.OrderByDescending(t => t.Date).Select(t => $"{t.Date:d MMM yyyy}  {t.Amount:+0.00;-0.00}"));
        await Ui.Dialogs.AlertAsync($"Gift card {full.Code}",
            $"For {full.RecipientName}\nIssued {full.IssuedOn:d MMM yyyy} · {Formatting.Money(full.InitialValue)}\nBalance {Formatting.Money(full.Balance)} · {full.Status}\n\n{lines}");
    }

    // ───────────── Promotions ─────────────

    [RelayCommand] private Task NewPromotion() => EditPromotionAsync(new Promotion { Name = "", Value = 10 }, true);
    [RelayCommand] private Task EditPromotion(Promotion? p) => p is null ? Task.CompletedTask : EditPromotionAsync(p, false);

    private async Task EditPromotionAsync(Promotion p, bool isNew)
    {
        var editor = new PromotionEditorViewModel(Ui, _marketing, p, isNew);
        if (await Ui.Dialogs.ShowAsync(editor))
            await RunAsync(async () =>
            {
                var promos = await _marketing.GetPromotionsAsync();
                Promotions.Clear();
                foreach (var x in promos) Promotions.Add(x);
            });
    }
}

public sealed partial class PackageItemRow : ObservableObject
{
    private readonly Action _changed;
    public PackageItemRow(Action changed) => _changed = changed;
    [ObservableProperty] private Service? _service;
    [ObservableProperty] private int _quantity = 1;
    partial void OnServiceChanged(Service? value) => _changed();
    partial void OnQuantityChanged(int value) => _changed();
}

public sealed partial class PackageEditorViewModel : ServiceDialogViewModel
{
    private readonly MarketingService _marketing;
    private readonly CatalogService _catalog;
    private readonly Package _source;
    private readonly bool _isNew;

    public PackageEditorViewModel(UiContext ui, MarketingService marketing, CatalogService catalog, Package source, bool isNew) : base(ui)
    {
        _marketing = marketing;
        _catalog = catalog;
        _source = source;
        _isNew = isNew;
        Title = isNew ? "New package" : "Edit package";
        Name = source.Name; Description = source.Description; Price = source.Price; ValidityDays = source.ValidityDays; IsActive = source.IsActive;
    }

    public override double DialogWidth => 640;
    public List<Service> ServiceOptions { get; private set; } = new();
    public ObservableCollection<PackageItemRow> Items { get; } = new();

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private decimal _price;
    [ObservableProperty] private int _validityDays = 365;
    [ObservableProperty] private bool _isActive = true;

    public decimal ListValue => Items.Sum(i => i.Quantity * (i.Service?.Price ?? 0));
    public string SavingText => ListValue <= 0 ? "" : Price < ListValue ? $"Client saves {Formatting.Money(ListValue - Price)} ({(ListValue - Price) / ListValue * 100:0}%) vs {Formatting.Money(ListValue)} at list price" : $"List value {Formatting.Money(ListValue)}";
    private void Changed() { OnPropertyChanged(nameof(ListValue)); OnPropertyChanged(nameof(SavingText)); }
    partial void OnPriceChanged(decimal value) => Changed();

    public async Task InitializeAsync()
    {
        ServiceOptions = (await _catalog.GetServicesAsync()).OrderBy(s => s.Name).ToList();
        OnPropertyChanged(nameof(ServiceOptions));
        foreach (var i in _source.Items)
            Items.Add(new PackageItemRow(Changed) { Service = ServiceOptions.FirstOrDefault(s => s.Id == i.ServiceId), Quantity = i.Quantity });
        if (Items.Count == 0) AddItem();
        Changed();
    }

    [RelayCommand] private void AddItem() { Items.Add(new PackageItemRow(Changed) { Service = ServiceOptions.FirstOrDefault(), Quantity = 1 }); Changed(); }
    [RelayCommand] private void RemoveItem(PackageItemRow? r) { if (r is not null) { Items.Remove(r); Changed(); } }

    [RelayCommand]
    private async Task Save()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Ui.Toasts.Warning("Name the package."); return; }
        var p = new Package
        {
            Id = _isNew ? Guid.NewGuid() : _source.Id, Name = Name.Trim(), Description = Description.Trim(), Price = Price, ValidityDays = ValidityDays, IsActive = IsActive,
            Items = Items.Where(i => i.Service is not null && i.Quantity > 0).Select(i => new PackageItem { ServiceId = i.Service!.Id, Quantity = i.Quantity }).ToList()
        };
        await RunAsync(async () => { await _marketing.SavePackageAsync(p); Ui.Toasts.Success("Package saved"); Close(true); });
    }
}

public sealed partial class MembershipPlanEditorViewModel : ServiceDialogViewModel
{
    private readonly MarketingService _marketing;
    private readonly CatalogService _catalog;
    private readonly MembershipPlan _source;
    private readonly bool _isNew;

    public MembershipPlanEditorViewModel(UiContext ui, MarketingService marketing, CatalogService catalog, MembershipPlan source, bool isNew) : base(ui)
    {
        _marketing = marketing;
        _catalog = catalog;
        _source = source;
        _isNew = isNew;
        Title = isNew ? "New membership" : "Edit membership";
        Name = source.Name; Description = source.Description; Fee = source.Fee; IntervalMonths = source.BillingIntervalMonths;
        ServiceDiscount = source.ServiceDiscountPercent; RetailDiscount = source.RetailDiscountPercent; IncludedQuantity = source.IncludedQuantityPerPeriod;
        LoyaltyMultiplier = source.LoyaltyMultiplier; Color = source.Color; IsActive = source.IsActive;
    }

    public override double DialogWidth => 640;
    public List<Service> ServiceOptions { get; private set; } = new();
    public IReadOnlyList<int> Intervals { get; } = new[] { 1, 3, 6, 12 };
    public IReadOnlyList<string> Swatches { get; } = ThemeService.BrandPresets.Select(p => p.Hex).ToList();

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private decimal _fee;
    [ObservableProperty] private int _intervalMonths = 1;
    [ObservableProperty] private decimal _serviceDiscount;
    [ObservableProperty] private decimal _retailDiscount;
    [ObservableProperty] private Service? _includedService;
    [ObservableProperty] private int _includedQuantity;
    [ObservableProperty] private decimal _loyaltyMultiplier = 1;
    [ObservableProperty] private string _color = "#C9A24A";
    [ObservableProperty] private bool _isActive = true;

    public async Task InitializeAsync()
    {
        ServiceOptions = (await _catalog.GetServicesAsync()).OrderBy(s => s.Name).ToList();
        ServiceOptions.Insert(0, new Service { Id = Guid.Empty, Name = "No included service" });
        OnPropertyChanged(nameof(ServiceOptions));
        IncludedService = ServiceOptions.FirstOrDefault(s => s.Id == _source.IncludedServiceId) ?? ServiceOptions[0];
    }

    [RelayCommand] private void PickColor(string? hex) { if (!string.IsNullOrEmpty(hex)) Color = hex; }

    [RelayCommand]
    private async Task Save()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Ui.Toasts.Warning("Name the membership."); return; }
        if (ServiceDiscount is < 0 or > 100 || RetailDiscount is < 0 or > 100) { Ui.Toasts.Warning("Discounts must be between 0 and 100%."); return; }
        var included = IncludedService?.Id is { } id && id != Guid.Empty ? id : (Guid?)null;
        var p = new MembershipPlan
        {
            Id = _isNew ? Guid.NewGuid() : _source.Id, Name = Name.Trim(), Description = Description.Trim(), Fee = Fee, BillingIntervalMonths = IntervalMonths,
            ServiceDiscountPercent = ServiceDiscount, RetailDiscountPercent = RetailDiscount, IncludedServiceId = included,
            IncludedQuantityPerPeriod = included is null ? 0 : IncludedQuantity, LoyaltyMultiplier = LoyaltyMultiplier, Color = Color, IsActive = IsActive
        };
        await RunAsync(async () => { await _marketing.SaveMembershipPlanAsync(p); Ui.Toasts.Success("Membership saved"); Close(true); });
    }
}

public sealed partial class PromotionEditorViewModel : ServiceDialogViewModel
{
    private readonly MarketingService _marketing;
    private readonly Promotion _source;
    private readonly bool _isNew;

    public PromotionEditorViewModel(UiContext ui, MarketingService marketing, Promotion source, bool isNew) : base(ui)
    {
        _marketing = marketing;
        _source = source;
        _isNew = isNew;
        Title = isNew ? "New promotion" : "Edit promotion";
        Name = source.Name; Code = source.Code; Type = source.Type; Value = source.Value; AppliesToServices = source.AppliesToServices;
        AppliesToRetail = source.AppliesToRetail; MinimumSpend = source.MinimumSpend; StartsOn = source.StartsOn; EndsOn = source.EndsOn;
        MaxUses = source.MaxUses?.ToString() ?? ""; IsActive = source.IsActive;
    }

    public override double DialogWidth => 600;
    public Array Types { get; } = Enum.GetValues(typeof(DiscountType));

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _code = "";
    [ObservableProperty] private DiscountType _type;
    [ObservableProperty] private decimal _value;
    [ObservableProperty] private bool _appliesToServices = true;
    [ObservableProperty] private bool _appliesToRetail = true;
    [ObservableProperty] private decimal _minimumSpend;
    [ObservableProperty] private DateTime? _startsOn;
    [ObservableProperty] private DateTime? _endsOn;
    [ObservableProperty] private string _maxUses = "";
    [ObservableProperty] private bool _isActive = true;

    [RelayCommand]
    private void Generate() => Code = (Name.Length > 0 ? new string(Name.ToUpperInvariant().Where(char.IsLetter).Take(6).ToArray()) : "SALON") + Random.Shared.Next(10, 99);

    [RelayCommand]
    private async Task Save()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Ui.Toasts.Warning("Name the promotion."); return; }
        if (Type == DiscountType.Percentage && Value is <= 0 or > 100) { Ui.Toasts.Warning("Percentage must be between 1 and 100."); return; }
        var p = new Promotion
        {
            Id = _isNew ? Guid.NewGuid() : _source.Id, Name = Name.Trim(), Code = Code.Trim().ToUpperInvariant(), Type = Type, Value = Value,
            AppliesToServices = AppliesToServices, AppliesToRetail = AppliesToRetail, MinimumSpend = MinimumSpend, StartsOn = StartsOn, EndsOn = EndsOn,
            MaxUses = int.TryParse(MaxUses, out var m) && m > 0 ? m : null, TimesUsed = _source.TimesUsed, IsActive = IsActive
        };
        await RunAsync(async () => { await _marketing.SavePromotionAsync(p); Ui.Toasts.Success("Promotion saved"); Close(true); });
    }
}
