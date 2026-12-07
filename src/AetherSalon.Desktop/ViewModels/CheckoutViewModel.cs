using System.Collections.ObjectModel;
using AetherSalon.Application.Calculations;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AetherSalon.Desktop.ViewModels;

/// <summary>A catalogue tile on the till.</summary>
public sealed record CatalogTile(string Kind, object Item, string Name, string Detail, decimal Price, string Color, string Category, bool LowStock = false);

public sealed partial class TicketLineViewModel : ObservableObject
{
    private readonly CheckoutViewModel _owner;

    public TicketLineViewModel(CheckoutViewModel owner, TicketLine line)
    {
        _owner = owner;
        Line = line;
        _staffMember = owner.StaffChoices.FirstOrDefault(s => s.Id == line.StaffId);
    }

    public TicketLine Line { get; }
    public IReadOnlyList<Staff> StaffChoices => _owner.StaffChoices;
    public bool IsService => Line.Type == TicketLineType.Service;
    public bool IsProduct => Line.Type == TicketLineType.Product;
    public bool HasStaff => Line.Type is TicketLineType.Service or TicketLineType.Product;
    public bool IsRedeemed => Line.ClientPackageItemId is not null;
    public bool HasDiscount => Line.LineDiscount > 0 || Line.AllocatedDiscount > 0;
    public string DiscountText => Line.LineDiscount > 0 ? $"−{Formatting.Money(Line.LineDiscount)} {Line.DiscountReason}".Trim() : Line.AllocatedDiscount > 0 ? $"−{Formatting.Money(Line.AllocatedDiscount)} ticket discount" : "";
    public string Glyph => Line.Type switch
    {
        TicketLineType.Service => "",
        TicketLineType.Product => "",
        TicketLineType.GiftCardSale => "",
        TicketLineType.PackageSale => "",
        TicketLineType.MembershipSale => "",
        _ => ""
    };
    public bool CanRedeemPackage => IsService && !IsRedeemed && _owner.PackageItemFor(Line) is not null;

    [ObservableProperty] private Staff? _staffMember;

    partial void OnStaffMemberChanged(Staff? value)
    {
        Line.StaffId = value?.Id;
        Line.StaffName = value?.FullName ?? "";
        _owner.Refresh();
    }

    public void Notify()
    {
        OnPropertyChanged(nameof(Line));
        OnPropertyChanged(nameof(IsRedeemed));
        OnPropertyChanged(nameof(HasDiscount));
        OnPropertyChanged(nameof(DiscountText));
        OnPropertyChanged(nameof(CanRedeemPackage));
    }

    [RelayCommand] private void Remove() => _owner.RemoveLine(this);
    [RelayCommand] private void Increase() => _owner.ChangeQuantity(this, 1);
    [RelayCommand] private void Decrease() => _owner.ChangeQuantity(this, -1);
    [RelayCommand] private Task Discount() => _owner.DiscountLineAsync(this);
    [RelayCommand] private void Redeem() => _owner.RedeemPackage(this);
}

public sealed record TipSplitRow(string Name, decimal Amount);

public sealed record PaymentRow(Payment Payment, bool Persisted)
{
    public string Label => Payment.Method switch
    {
        PaymentMethod.GiftCard => $"Gift card {Payment.Reference}",
        PaymentMethod.LoyaltyPoints => $"Points ({Payment.Reference})",
        PaymentMethod.Deposit => "Deposit",
        PaymentMethod.MobileWallet => "Mobile wallet",
        PaymentMethod.BankTransfer => "Bank transfer",
        PaymentMethod.HouseAccount => "House account",
        _ => Payment.Method.ToString()
    };
}

/// <summary>
/// The till: tap services/products, pick who did what, apply discounts/promos/packages,
/// take tips and split tenders, then celebrate with a receipt and a rebooking suggestion.
/// </summary>
public sealed partial class CheckoutViewModel : PageViewModel
{
    private readonly CheckoutService _checkout;
    private readonly CatalogService _catalog;
    private readonly InventoryService _inventory;
    private readonly MarketingService _marketing;
    private readonly AppointmentService _appointments;
    private readonly ReceiptService _receipts;
    private HashSet<Guid> _persistedPayments = new();
    private List<CatalogTile> _allTiles = new();
    private ClientWallet? _wallet;
    private bool _suppressClient;

    public CheckoutViewModel(UiContext ui, CheckoutService checkout, CatalogService catalog, InventoryService inventory, MarketingService marketing,
        AppointmentService appointments, ReceiptService receipts, ClientPickerViewModel picker) : base(ui)
    {
        _checkout = checkout;
        _catalog = catalog;
        _inventory = inventory;
        _marketing = marketing;
        _appointments = appointments;
        _receipts = receipts;
        Client = picker;
        Client.SelectionChanged += async (_, _) => await OnClientChangedAsync();
    }

    public override string Title => "Checkout";
    public override string Subtitle => Ticket is null ? "" : string.IsNullOrEmpty(Ticket.Number) ? "New sale" : $"Ticket {Ticket.Number}";

    public ClientPickerViewModel Client { get; }
    public List<Staff> StaffChoices { get; private set; } = new();
    public ObservableCollection<TicketLineViewModel> Lines { get; } = new();
    public ObservableCollection<PaymentRow> Payments { get; } = new();
    public ObservableCollection<CatalogTile> Tiles { get; } = new();
    public ObservableCollection<string> Categories { get; } = new();
    public ObservableCollection<Ticket> OpenTickets { get; } = new();
    public ObservableCollection<Ticket> RecentSales { get; } = new();
    public ObservableCollection<TipSplitRow> TipSplit { get; } = new();
    public ObservableCollection<ClientPackage> WalletPackages { get; } = new();
    public IReadOnlyList<decimal> TipPresets => Ui.Settings.Current.TipPresets;
    public IReadOnlyList<PaymentMethod> Methods { get; } = new[] { PaymentMethod.Cash, PaymentMethod.Card, PaymentMethod.MobileWallet, PaymentMethod.BankTransfer, PaymentMethod.GiftCard, PaymentMethod.LoyaltyPoints };

    [ObservableProperty] private Ticket? _ticket;
    [ObservableProperty] private string _tab = "Services";
    [ObservableProperty] private string _category = "All";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private Staff? _defaultStaff;
    [ObservableProperty] private PaymentMethod _method = PaymentMethod.Card;
    [ObservableProperty] private decimal _amount;
    [ObservableProperty] private string _reference = "";
    [ObservableProperty] private string _promoCode = "";
    [ObservableProperty] private decimal _customTip;
    [ObservableProperty] private string _giftCardRecipient = "";
    [ObservableProperty] private decimal _giftCardValue = 50;
    [ObservableProperty] private bool _showSuccess;
    [ObservableProperty] private decimal _changeDue;
    [ObservableProperty] private int _pointsEarned;
    [ObservableProperty] private Guid? _completedTicketId;
    [ObservableProperty] private string _rebookText = "";
    [ObservableProperty] private AvailableSlot? _rebookSlot;
    [ObservableProperty] private string _membershipText = "";

    public bool HasLines => Lines.Count > 0;
    public bool HasClient => Ticket?.ClientId is not null;
    public bool IsSaved => Ticket is not null && !string.IsNullOrEmpty(Ticket.Number);
    public bool CanVoid => IsSaved && (Can(Permissions.CheckoutVoid) || Can(Permissions.CheckoutRefund));
    public bool CanDiscount => Can(Permissions.CheckoutDiscount);
    public bool NeedsReference => Method is PaymentMethod.GiftCard or PaymentMethod.Card or PaymentMethod.BankTransfer;
    public string ReferenceHint => Method == PaymentMethod.GiftCard ? "Gift card code" : "Reference / last 4 (optional)";
    public decimal Subtotal => Ticket?.Subtotal ?? 0;
    public decimal DiscountTotal => Ticket?.DiscountTotal ?? 0;
    public decimal TaxTotal => Ticket?.TaxTotal ?? 0;
    public decimal TipTotal => Ticket?.TipTotal ?? 0;
    public decimal Total => Ticket?.Total ?? 0;
    public decimal Paid => Ticket?.PaidTotal ?? 0;
    public decimal Balance => Ticket?.Balance ?? 0;
    public bool IsPaidInFull => Ticket is not null && Ticket.Lines.Count > 0 && Ticket.Balance <= 0;
    public string TaxLabel => Ui.Settings.Current.TaxLabel + (Ui.Settings.Current.PricesIncludeTax ? " (incl.)" : "");
    public string PointsText => _wallet is null ? "" : $"{_wallet.LoyaltyPoints} pts · worth {Formatting.Money(_wallet.LoyaltyValue)}";

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        await RunAsync(async () =>
        {
            if (StaffChoices.Count == 0 || !HasLoaded) await LoadCatalogAsync();
            switch (parameter)
            {
                case CheckoutRequest { TicketId: { } tid }:
                    await LoadTicketAsync(tid);
                    break;
                case CheckoutRequest { AppointmentId: { } aid }:
                    await StartTicketAsync(await _checkout.OpenFromAppointmentAsync(aid));
                    break;
                case CheckoutRequest { ClientId: { } cid }:
                    await StartTicketAsync(await _checkout.NewTicketAsync(cid));
                    break;
                default:
                    if (Ticket is null || ShowSuccess) await StartTicketAsync(await _checkout.NewTicketAsync(null));
                    break;
            }
            await LoadSideListsAsync();
        });
    }

    private async Task LoadCatalogAsync()
    {
        StaffChoices = (await _appointments.GetBookableStaffAsync()).ToList();
        var me = Ui.Session.CurrentStaff;
        if (me is not null && StaffChoices.All(s => s.Id != me.Id)) StaffChoices.Add(me);
        OnPropertyChanged(nameof(StaffChoices));
        DefaultStaff = StaffChoices.FirstOrDefault(s => s.Id == me?.Id) ?? StaffChoices.FirstOrDefault();

        var services = await _catalog.GetServicesAsync();
        var products = await _inventory.GetProductsAsync();
        var packages = await _marketing.GetPackagesAsync();
        var plans = await _marketing.GetMembershipPlansAsync();

        _allTiles = services.Select(s => new CatalogTile("Services", s, s.Name, Formatting.Duration(s.DurationMinutes), s.Price,
                string.IsNullOrEmpty(s.Color) ? s.Category?.Color ?? "#8B6FD6" : s.Color, s.Category?.Name ?? "Other"))
            .Concat(products.Where(p => p.IsSellable).Select(p => new CatalogTile("Retail", p, p.Name, $"{p.Brand} · {p.QuantityOnHand:0} in stock", p.RetailPrice, "#5E9B7E",
                string.IsNullOrEmpty(p.Category) ? p.Brand : p.Category, p.IsLowStock)))
            .Concat(packages.Select(p => new CatalogTile("Packages", p, p.Name, $"{p.Items.Sum(i => i.Quantity)} sessions · {p.ValidityDays} days", p.Price, "#C9A24A", "Packages")))
            .Concat(plans.Select(m => new CatalogTile("Packages", m, m.Name + " membership", $"{m.ServiceDiscountPercent:0}% off services · monthly", m.Fee, m.Color, "Memberships")))
            .ToList();
        FilterTiles();
    }

    private async Task LoadSideListsAsync()
    {
        OpenTickets.Clear();
        foreach (var t in await _checkout.GetOpenTicketsAsync()) if (t.Id != Ticket?.Id) OpenTickets.Add(t);
        RecentSales.Clear();
        foreach (var t in (await _checkout.ListAsync(DateTime.Today, DateTime.Today.AddDays(1))).Where(t => t.Status is TicketStatus.Paid or TicketStatus.Voided).OrderByDescending(t => t.ClosedAt).Take(12))
            RecentSales.Add(t);
    }

    partial void OnTabChanged(string value)
    {
        Category = "All";
        FilterTiles();
    }

    partial void OnCategoryChanged(string value) => FilterTiles();
    partial void OnSearchChanged(string value) => FilterTiles();
    partial void OnMethodChanged(PaymentMethod value)
    {
        OnPropertyChanged(nameof(NeedsReference));
        OnPropertyChanged(nameof(ReferenceHint));
        Reference = "";
    }

    private void FilterTiles()
    {
        var inTab = _allTiles.Where(t => t.Kind == Tab).ToList();
        var cats = inTab.Select(t => t.Category).Distinct().OrderBy(c => c).ToList();
        if (!Categories.SequenceEqual(cats.Prepend("All")))
        {
            Categories.Clear();
            Categories.Add("All");
            foreach (var c in cats) Categories.Add(c);
        }
        var q = Search.Trim();
        Tiles.Clear();
        foreach (var t in inTab.Where(t => (Category == "All" || t.Category == Category) && (q.Length == 0 || t.Name.Contains(q, StringComparison.OrdinalIgnoreCase))))
            Tiles.Add(t);
    }

    private async Task StartTicketAsync(Ticket ticket)
    {
        ShowSuccess = false;
        CompletedTicketId = null;
        RebookSlot = null;
        RebookText = "";
        Ticket = ticket;
        _persistedPayments = string.IsNullOrEmpty(ticket.Number) ? new HashSet<Guid>() : ticket.Payments.Select(p => p.Id).ToHashSet();
        Lines.Clear();
        foreach (var l in ticket.Lines.OrderBy(l => l.SortOrder)) Lines.Add(new TicketLineViewModel(this, l));
        _suppressClient = true;
        Client.SetClient(ticket.Client);
        _suppressClient = false;
        await LoadWalletAsync();
        PromoCode = "";
        CustomTip = ticket.TipTotal;
        Refresh();
    }

    private async Task LoadTicketAsync(Guid id)
    {
        var t = await _checkout.GetAsync(id);
        if (t is null) { Ui.Toasts.Warning("Ticket not found."); return; }
        if (t.Status is TicketStatus.Paid or TicketStatus.Voided or TicketStatus.Refunded)
        {
            await StartTicketAsync(t);
            CompletedTicketId = t.Id;
            ShowSuccess = t.Status == TicketStatus.Paid;
            ChangeDue = 0;
            PointsEarned = t.LoyaltyPointsEarned;
            if (t.Status != TicketStatus.Paid) Ui.Toasts.Info($"Ticket {t.Number} is {t.Status.ToString().ToLowerInvariant()}.");
            return;
        }
        await StartTicketAsync(t);
    }

    private async Task OnClientChangedAsync()
    {
        if (_suppressClient || Ticket is null) return;
        Ticket.ClientId = Client.Selected?.Id;
        Ticket.Client = Client.Selected;
        await LoadWalletAsync();
        Refresh();
    }

    private async Task LoadWalletAsync()
    {
        WalletPackages.Clear();
        _wallet = null;
        MembershipText = "";
        if (Ticket?.ClientId is { } cid)
        {
            _wallet = await _checkout.GetWalletAsync(cid);
            foreach (var p in _wallet.Packages) WalletPackages.Add(p);
            if (_wallet.Membership is { } m)
                MembershipText = $"{m.Plan?.Name ?? "Member"} · {m.CreditsRemaining} credits";
        }
        OnPropertyChanged(nameof(PointsText));
        foreach (var l in Lines) l.Notify();
    }

    internal ClientPackageItem? PackageItemFor(TicketLine line)
    {
        if (_wallet is null || line.Type != TicketLineType.Service) return null;
        return _wallet.Packages.SelectMany(p => p.Items)
            .FirstOrDefault(i => i.ServiceId == line.ItemId && i.Remaining - Ticket!.Lines.Count(l => l.ClientPackageItemId == i.Id) > 0);
    }

    /// <summary>Re-reads every total after the calculator ran.</summary>
    public void Refresh()
    {
        if (Ticket is not null) TicketCalculator.Recalculate(Ticket);
        foreach (var l in Lines) l.Notify();
        Payments.Clear();
        if (Ticket is not null)
            foreach (var p in Ticket.Payments.Where(p => !p.IsVoided)) Payments.Add(new PaymentRow(p, _persistedPayments.Contains(p.Id)));
        TipSplit.Clear();
        if (Ticket is { TipTotal: > 0 })
            foreach (var s in _checkout.PreviewTipSplit(Ticket)) TipSplit.Add(new TipSplitRow(s.IsPool ? "Tip pool" : StaffName(s.StaffId), s.Amount));
        Amount = Math.Max(0, Balance);
        foreach (var p in new[] { nameof(Subtotal), nameof(DiscountTotal), nameof(TaxTotal), nameof(TipTotal), nameof(Total), nameof(Paid), nameof(Balance),
                     nameof(IsPaidInFull), nameof(HasLines), nameof(HasClient), nameof(IsSaved), nameof(CanVoid), nameof(Subtitle), nameof(TaxLabel) })
            OnPropertyChanged(p);
    }

    public string StaffName(Guid? id) => StaffChoices.FirstOrDefault(s => s.Id == id)?.FirstName ?? "Pool";

    #region Adding items
    [RelayCommand]
    private async Task AddTile(CatalogTile? tile)
    {
        if (tile is null || Ticket is null) return;
        try
        {
            TicketLine line;
            switch (tile.Item)
            {
                case Service s:
                    line = _checkout.AddService(Ticket, s, DefaultStaff, null, _wallet?.Membership);
                    break;
                case Product p:
                    var existing = Lines.FirstOrDefault(l => l.Line.Type == TicketLineType.Product && l.Line.ItemId == p.Id && l.Line.StaffId == DefaultStaff?.Id);
                    line = _checkout.AddProduct(Ticket, p, DefaultStaff, 1, _wallet?.Membership);
                    if (existing is not null) { Refresh(); return; }
                    if (p.QuantityOnHand <= 0) Ui.Toasts.Warning($"{p.Name} shows no stock on hand — sale will go negative.");
                    break;
                case Package pk:
                    line = _checkout.AddPackageSale(Ticket, pk);
                    break;
                case MembershipPlan mp:
                    line = _checkout.AddMembershipSale(Ticket, mp);
                    break;
                default:
                    return;
            }
            Lines.Add(new TicketLineViewModel(this, line));
            Refresh();
        }
        catch (AetherSalon.Application.Abstractions.BusinessRuleException ex)
        {
            Ui.Toasts.Warning(ex.Message);
        }
        await Task.CompletedTask;
    }

    [RelayCommand]
    private async Task ScanBarcode()
    {
        var code = await Ui.Dialogs.PromptAsync("Scan product", "Scan or type a barcode / SKU.", "", "Barcode");
        if (string.IsNullOrWhiteSpace(code)) return;
        var p = await _inventory.FindByBarcodeAsync(code.Trim());
        if (p is null) { Ui.Toasts.Warning("No product with that barcode."); return; }
        await AddTile(new CatalogTile("Retail", p, p.Name, "", p.RetailPrice, "", ""));
    }

    [RelayCommand]
    private void AddGiftCard()
    {
        if (Ticket is null) return;
        try
        {
            var line = _checkout.AddGiftCardSale(Ticket, GiftCardValue, GiftCardRecipient);
            Lines.Add(new TicketLineViewModel(this, line));
            GiftCardRecipient = "";
            Refresh();
            Ui.Toasts.Success($"Gift card {line.Reference} added");
        }
        catch (AetherSalon.Application.Abstractions.BusinessRuleException ex) { Ui.Toasts.Warning(ex.Message); }
    }

    internal void RemoveLine(TicketLineViewModel vm)
    {
        if (Ticket is null) return;
        _checkout.RemoveLine(Ticket, vm.Line);
        Lines.Remove(vm);
        Refresh();
    }

    internal void ChangeQuantity(TicketLineViewModel vm, int delta)
    {
        if (Ticket is null) return;
        var q = vm.Line.Quantity + delta;
        if (q <= 0) { RemoveLine(vm); return; }
        vm.Line.Quantity = q;
        Refresh();
    }

    internal async Task DiscountLineAsync(TicketLineViewModel vm)
    {
        if (Ticket is null) return;
        if (!await EnsureDiscountRightsAsync()) return;
        var input = await Ui.Dialogs.PromptAsync("Line discount", $"Discount for {vm.Line.Description}. Enter a percentage like 10% or an amount like 5. Leave empty to remove.", "", "e.g. 10%");
        if (input is null) return;
        var (type, value) = ParseDiscount(input);
        if (CanDiscount)
        {
            _checkout.ApplyLineDiscount(Ticket, vm.Line, type, value, type is null ? "" : "Manual");
        }
        else
        {
            vm.Line.LineDiscountType = value > 0 ? type : null;
            vm.Line.LineDiscountValue = value > 0 ? value : 0;
            vm.Line.DiscountReason = type is null ? "" : "Manager approved";
        }
        Refresh();
    }

    internal void RedeemPackage(TicketLineViewModel vm)
    {
        if (Ticket is null) return;
        var item = PackageItemFor(vm.Line);
        if (item is null) { Ui.Toasts.Warning("No package sessions left for this service."); return; }
        try
        {
            _checkout.RedeemPackage(Ticket, vm.Line, item);
            Refresh();
            Ui.Toasts.Success($"Redeemed 1 × {item.ServiceName} from package");
        }
        catch (AetherSalon.Application.Abstractions.BusinessRuleException ex) { Ui.Toasts.Warning(ex.Message); }
    }

    private static (DiscountType? Type, decimal Value) ParseDiscount(string input)
    {
        var s = input.Trim();
        if (s.Length == 0) return (null, 0);
        var pct = s.EndsWith('%');
        var number = decimal.TryParse(s.TrimEnd('%').Trim().TrimStart('$'), out var v) ? v : 0;
        return pct ? (DiscountType.Percentage, number / 100m) : (DiscountType.Fixed, number);
    }

    /// <summary>Without the discount permission, a manager can approve with their PIN.</summary>
    private async Task<bool> EnsureDiscountRightsAsync()
    {
        if (CanDiscount) return true;
        var pin = await Ui.Dialogs.PromptAsync("Manager approval", "Discounts need a manager. Ask them to enter their PIN.", "", "Manager PIN", secret: true);
        if (string.IsNullOrEmpty(pin)) return false;
        var ok = await Ui.Get<AuthService>().VerifyOverrideAsync(pin, Permissions.CheckoutDiscount);
        if (!ok) Ui.Toasts.Warning("That PIN can't approve discounts.");
        return ok;
    }
    #endregion

    #region Discounts & tips
    [RelayCommand]
    private async Task TicketDiscount()
    {
        if (Ticket is null || !await EnsureDiscountRightsAsync()) return;
        var input = await Ui.Dialogs.PromptAsync("Discount whole ticket", "Enter a percentage like 15% or an amount like 20. Leave empty to remove.", "", "e.g. 15%");
        if (input is null) return;
        var (type, value) = ParseDiscount(input);
        var reason = type is null ? "" : await Ui.Dialogs.PromptAsync("Reason", "Why is this discount being given?", "", "e.g. Service recovery") ?? "";
        if (CanDiscount)
        {
            _checkout.ApplyManualDiscount(Ticket, type, value, reason);
        }
        else
        {
            // A manager approved with their PIN (audited when the ticket is saved).
            Ticket.DiscountType = value > 0 ? type : null;
            Ticket.DiscountValue = value > 0 ? value : 0;
            Ticket.DiscountReason = string.IsNullOrWhiteSpace(reason) ? "Manager approved" : reason + " (manager approved)";
            Ticket.PromotionId = null;
        }
        Refresh();
    }

    [RelayCommand]
    private async Task ApplyPromo()
    {
        if (Ticket is null || string.IsNullOrWhiteSpace(PromoCode)) return;
        await RunAsync(async () =>
        {
            var promo = await _checkout.ApplyPromotionAsync(Ticket, PromoCode);
            Refresh();
            Ui.Toasts.Success($"{promo.Name} applied");
        });
    }

    [RelayCommand]
    private void TipPercent(decimal percent)
    {
        if (Ticket is null) return;
        _checkout.SetTip(Ticket, _checkout.TipFromPercent(Ticket, percent));
        CustomTip = Ticket.TipTotal;
        Refresh();
    }

    [RelayCommand]
    private void ApplyCustomTip()
    {
        if (Ticket is null) return;
        _checkout.SetTip(Ticket, CustomTip);
        Refresh();
    }

    [RelayCommand]
    private void NoTip()
    {
        CustomTip = 0;
        ApplyCustomTip();
    }
    #endregion

    #region Payments
    [RelayCommand]
    private void SelectMethod(PaymentMethod method) => Method = method;

    [RelayCommand]
    private void QuickCash(decimal amount)
    {
        Method = PaymentMethod.Cash;
        Amount = amount;
    }

    public IReadOnlyList<decimal> QuickCashAmounts
    {
        get
        {
            var b = Balance;
            if (b <= 0) return Array.Empty<decimal>();
            var list = new List<decimal> { b };
            foreach (var note in new[] { 10m, 20m, 50m, 100m })
            {
                var rounded = Math.Ceiling(b / note) * note;
                if (rounded > b && !list.Contains(rounded)) list.Add(rounded);
            }
            return list.Take(4).ToList();
        }
    }

    partial void OnAmountChanged(decimal value) => OnPropertyChanged(nameof(QuickCashAmounts));

    [RelayCommand]
    private async Task AddPayment()
    {
        if (Ticket is null) return;
        if (Amount <= 0) { Ui.Toasts.Info("Enter an amount."); return; }
        if (Method == PaymentMethod.GiftCard && string.IsNullOrWhiteSpace(Reference)) { Ui.Toasts.Warning("Enter the gift card code."); return; }
        await RunAsync(async () =>
        {
            var p = await _checkout.AddPaymentAsync(Ticket, Method, Amount, Reference);
            Reference = "";
            Refresh();
            if (p.Change > 0) Ui.Toasts.Info($"Change due: {Formatting.Money(p.Change)}");
        });
        if (IsPaidInFull) await Complete();
    }

    [RelayCommand]
    private void RemovePayment(PaymentRow? row)
    {
        if (Ticket is null || row is null) return;
        try
        {
            _checkout.RemovePayment(Ticket, row.Payment, row.Persisted);
            Refresh();
        }
        catch (AetherSalon.Application.Abstractions.BusinessRuleException ex) { Ui.Toasts.Warning(ex.Message); }
    }

    [RelayCommand]
    private async Task Complete()
    {
        if (Ticket is null) return;
        if (!HasLines) { Ui.Toasts.Info("The ticket is empty."); return; }
        CheckoutCompletion? done = null;
        await RunAsync(async () => done = await _checkout.SaveAsync(Ticket));
        if (done is null) return;

        if (!done.IsFullyPaid)
        {
            Ui.Toasts.Success($"Ticket {done.Ticket.Number} saved — {Formatting.Money(done.Ticket.Balance)} still due");
            await StartTicketAsync(await _checkout.NewTicketAsync(null));
            await LoadSideListsAsync();
            return;
        }

        CompletedTicketId = done.Ticket.Id;
        ChangeDue = done.ChangeDue;
        PointsEarned = done.PointsEarned;
        Ticket.Number = done.Ticket.Number;
        ShowSuccess = true;
        await SuggestRebookAsync(done.Ticket);
        await LoadSideListsAsync();
        await LoadCatalogStockAsync();
    }

    private async Task LoadCatalogStockAsync()
    {
        // Stock levels changed; refresh retail tiles quietly.
        try { await LoadCatalogAsync(); } catch { /* non-critical */ }
    }

    private async Task SuggestRebookAsync(Ticket t)
    {
        RebookSlot = null;
        RebookText = "";
        var service = t.Lines.FirstOrDefault(l => l.Type == TicketLineType.Service && l.ItemId is not null);
        if (t.ClientId is not { } cid || service?.ItemId is not { } sid) return;
        try
        {
            var (suggestion, slot) = await _appointments.SuggestRebookAsync(cid, sid, service.StaffId);
            RebookSlot = slot;
            RebookText = slot is null
                ? $"Suggest rebooking around {suggestion.SuggestedDate:ddd d MMM} ({suggestion.Reason})."
                : $"{suggestion.Reason}. Next free: {slot.Start:ddd d MMM, h:mm tt} with {slot.StaffName}.";
        }
        catch { /* advisory only */ }
    }

    [RelayCommand]
    private async Task BookRebook()
    {
        if (RebookSlot is null || Ticket?.ClientId is not { } cid) return;
        var service = Ticket.Lines.First(l => l.Type == TicketLineType.Service && l.ItemId is not null);
        await RunAsync(async () =>
        {
            var r = await _appointments.SaveAsync(new AppointmentDraft
            {
                ClientId = cid,
                Start = RebookSlot.Start,
                Source = AppointmentSource.InPerson,
                OverrideWarnings = true,
                Items = { new AppointmentItemDraft { ServiceId = service.ItemId!.Value, StaffId = RebookSlot.StaffId } }
            });
            if (r.Saved) Ui.Toasts.Success($"Rebooked for {RebookSlot.Start:ddd d MMM, h:mm tt} 🎉");
            RebookSlot = null;
            RebookText = "";
        });
    }

    [RelayCommand] private Task PrintReceipt() => CompletedTicketId is { } id ? RunAsync(() => _receipts.PrintAsync(id)) : Task.CompletedTask;
    [RelayCommand] private Task SavePdf() => CompletedTicketId is { } id ? RunAsync(() => _receipts.SavePdfAsync(id)) : Task.CompletedTask;
    [RelayCommand] private Task ShareWhatsApp() => CompletedTicketId is { } id ? RunAsync(() => _receipts.ShareWhatsAppAsync(id)) : Task.CompletedTask;
    #endregion

    #region Ticket management
    [RelayCommand]
    private async Task NewSale()
    {
        if (HasLines && !IsSaved && !ShowSuccess && !await Ui.Dialogs.ConfirmAsync("Start a new sale?", "The current ticket hasn't been saved and will be discarded.", "Discard"))
            return;
        await RunAsync(async () =>
        {
            await StartTicketAsync(await _checkout.NewTicketAsync(null));
            await LoadSideListsAsync();
        });
    }

    [RelayCommand]
    private async Task Park()
    {
        if (Ticket is null || !HasLines) return;
        await RunAsync(async () =>
        {
            var r = await _checkout.SaveAsync(Ticket);
            Ui.Toasts.Success($"Ticket {r.Ticket.Number} parked");
            await StartTicketAsync(await _checkout.NewTicketAsync(null));
            await LoadSideListsAsync();
        });
    }

    [RelayCommand]
    private Task Resume(Ticket? t) => t is null ? Task.CompletedTask : RunAsync(async () =>
    {
        await LoadTicketAsync(t.Id);
        await LoadSideListsAsync();
    });

    [RelayCommand]
    private async Task Void()
    {
        if (Ticket is null || !IsSaved) return;
        var paid = Ticket.Status == TicketStatus.Paid || CompletedTicketId is not null;
        var reason = await Ui.Dialogs.PromptAsync(paid ? "Refund sale" : "Void ticket",
            paid ? "This reverses stock, commissions, tips, gift cards and loyalty. Reason:" : "Reason for voiding:", "", "Reason");
        if (string.IsNullOrWhiteSpace(reason)) return;
        await RunAsync(async () =>
        {
            await _checkout.VoidAsync(CompletedTicketId ?? Ticket.Id, reason);
            Ui.Toasts.Success(paid ? "Sale refunded" : "Ticket voided");
            await StartTicketAsync(await _checkout.NewTicketAsync(null));
            await LoadSideListsAsync();
        });
    }

    [RelayCommand]
    private Task OpenRecent(Ticket? t) => t is null ? Task.CompletedTask : RunAsync(() => LoadTicketAsync(t.Id));
    #endregion
}
