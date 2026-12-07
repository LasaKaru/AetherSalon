using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AetherSalon.Desktop.ViewModels;

/// <summary>Suppliers, purchase orders and goods-received notes (which update stock and weighted-average cost).</summary>
public sealed partial class PurchasingViewModel : PageViewModel
{
    private readonly PurchasingService _purchasing;
    private readonly InventoryService _inventory;
    private List<PurchaseOrder> _orders = new();

    public PurchasingViewModel(UiContext ui, PurchasingService purchasing, InventoryService inventory) : base(ui)
    {
        _purchasing = purchasing;
        _inventory = inventory;
    }

    public override string Title => "Purchasing";
    public override string Subtitle => $"{_orders.Count(o => o.Status is PurchaseOrderStatus.Sent or PurchaseOrderStatus.PartiallyReceived)} orders awaiting delivery";

    public IReadOnlyList<string> Tabs { get; } = new[] { "Orders", "Deliveries", "Suppliers" };
    public IReadOnlyList<string> StatusFilters { get; } = new[] { "Open", "Draft", "Sent", "Partially received", "Received", "Cancelled", "All" };

    public ObservableCollection<PurchaseOrder> Orders { get; } = new();
    public ObservableCollection<GoodsReceivedNote> Grns { get; } = new();
    public ObservableCollection<Supplier> Suppliers { get; } = new();

    [ObservableProperty] private string _tab = "Orders";
    [ObservableProperty] private string _statusFilter = "Open";
    [ObservableProperty] private PurchaseOrder? _selectedOrder;
    [ObservableProperty] private GoodsReceivedNote? _selectedGrn;

    public bool CanCreate => Can(Permissions.For(Permissions.Modules.Purchasing, Permissions.Actions.Create));
    public bool CanEdit => Can(Permissions.For(Permissions.Modules.Purchasing, Permissions.Actions.Edit));
    public bool CanPost => Can(Permissions.PurchasingPostGrn);
    public bool HasOrder => SelectedOrder is not null;
    public bool CanEditOrder => SelectedOrder?.Status is PurchaseOrderStatus.Draft or PurchaseOrderStatus.Sent;
    public bool CanReceiveOrder => SelectedOrder?.Status is PurchaseOrderStatus.Sent or PurchaseOrderStatus.PartiallyReceived or PurchaseOrderStatus.Draft;
    public bool CanSendOrder => SelectedOrder?.Status == PurchaseOrderStatus.Draft;
    public decimal OpenOrderValue => _orders.Where(o => o.Status is PurchaseOrderStatus.Draft or PurchaseOrderStatus.Sent or PurchaseOrderStatus.PartiallyReceived).Sum(o => o.Total);

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        if (parameter is "orders") { _tab = "Orders"; _statusFilter = "Draft"; OnPropertyChanged(nameof(Tab)); OnPropertyChanged(nameof(StatusFilter)); }
        await base.OnNavigatedToAsync(parameter);
    }

    protected override async Task LoadAsync()
    {
        _orders = await _purchasing.GetPurchaseOrdersAsync();
        ApplyOrders();
        var grns = await _purchasing.GetGrnsAsync();
        Grns.Clear();
        foreach (var g in grns) Grns.Add(g);
        var sups = await _purchasing.GetSuppliersAsync();
        Suppliers.Clear();
        foreach (var s in sups) Suppliers.Add(s);
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(OpenOrderValue));
    }

    partial void OnStatusFilterChanged(string value) => ApplyOrders();
    partial void OnSelectedOrderChanged(PurchaseOrder? value)
    {
        OnPropertyChanged(nameof(HasOrder));
        OnPropertyChanged(nameof(CanEditOrder));
        OnPropertyChanged(nameof(CanReceiveOrder));
        OnPropertyChanged(nameof(CanSendOrder));
    }

    private void ApplyOrders()
    {
        var keep = SelectedOrder?.Id;
        var q = StatusFilter switch
        {
            "Open" => _orders.Where(o => o.Status is PurchaseOrderStatus.Draft or PurchaseOrderStatus.Sent or PurchaseOrderStatus.PartiallyReceived),
            "Draft" => _orders.Where(o => o.Status == PurchaseOrderStatus.Draft),
            "Sent" => _orders.Where(o => o.Status == PurchaseOrderStatus.Sent),
            "Partially received" => _orders.Where(o => o.Status == PurchaseOrderStatus.PartiallyReceived),
            "Received" => _orders.Where(o => o.Status == PurchaseOrderStatus.Received),
            "Cancelled" => _orders.Where(o => o.Status == PurchaseOrderStatus.Cancelled),
            _ => _orders
        };
        Orders.Clear();
        foreach (var o in q) Orders.Add(o);
        SelectedOrder = Orders.FirstOrDefault(o => o.Id == keep) ?? Orders.FirstOrDefault();
    }

    // ───────────── Orders ─────────────

    [RelayCommand]
    private async Task NewOrder()
    {
        if (Suppliers.Count == 0) { Ui.Toasts.Warning("Add a supplier first."); Tab = "Suppliers"; return; }
        await EditOrderAsync(new PurchaseOrder { SupplierId = Suppliers[0].Id, OrderDate = DateTime.Today, ExpectedDate = DateTime.Today.AddDays(Suppliers[0].LeadTimeDays) });
    }

    [RelayCommand] private Task EditOrder() => SelectedOrder is { } o && CanEditOrder ? EditOrderAsync(o) : Task.CompletedTask;

    private async Task EditOrderAsync(PurchaseOrder po)
    {
        var editor = new PurchaseOrderEditorViewModel(Ui, _purchasing, _inventory, po, Suppliers.ToList());
        await editor.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(editor)) await RunAsync(LoadAsync);
    }

    [RelayCommand]
    private async Task MarkSent()
    {
        if (SelectedOrder is not { } o) return;
        await RunAsync(async () => { await _purchasing.SetPurchaseOrderStatusAsync(o.Id, PurchaseOrderStatus.Sent); await LoadAsync(); }, $"{o.Number} marked as sent");
    }

    [RelayCommand]
    private async Task CancelOrder()
    {
        if (SelectedOrder is not { } o) return;
        if (!await Ui.Dialogs.ConfirmAsync("Cancel order", $"Cancel {o.Number}?", "Cancel order", danger: true)) return;
        await RunAsync(async () => { await _purchasing.SetPurchaseOrderStatusAsync(o.Id, PurchaseOrderStatus.Cancelled); await LoadAsync(); }, "Order cancelled");
    }

    [RelayCommand]
    private void CopyOrder()
    {
        if (SelectedOrder is not { } o) return;
        var s = Ui.Settings.Current;
        var sb = new StringBuilder();
        sb.AppendLine($"Purchase order {o.Number} — {s.BusinessName}");
        sb.AppendLine($"To: {o.Supplier?.Name}{(string.IsNullOrEmpty(o.Supplier?.AccountNumber) ? "" : $" (account {o.Supplier!.AccountNumber})")}");
        sb.AppendLine($"Date: {o.OrderDate:d MMM yyyy}" + (o.ExpectedDate is { } e ? $" · needed by {e:d MMM yyyy}" : ""));
        sb.AppendLine();
        foreach (var l in o.Lines)
            sb.AppendLine($"{l.QuantityOrdered:0.##} × {l.Product?.Brand} {l.Product?.Name} {(string.IsNullOrEmpty(l.Product?.Sku) ? "" : $"[{l.Product!.Sku}]")}  @ {Formatting.Money(l.UnitCost)}");
        sb.AppendLine();
        sb.AppendLine($"Total: {Formatting.Money(o.Total)}");
        if (!string.IsNullOrWhiteSpace(o.Notes)) sb.AppendLine(o.Notes);
        try { Clipboard.SetText(sb.ToString()); Ui.Toasts.Success("Order copied — paste it into an email or message"); }
        catch { Ui.Toasts.Warning("Couldn't access the clipboard."); }
    }

    [RelayCommand]
    private async Task ReceiveOrder()
    {
        if (SelectedOrder is not { } o) return;
        var grn = await _purchasing.DraftGrnFromPurchaseOrderAsync(o.Id);
        await OpenGrnAsync(grn);
    }

    // ───────────── Deliveries ─────────────

    [RelayCommand]
    private async Task ReceiveWithoutOrder()
    {
        if (Suppliers.Count == 0) { Ui.Toasts.Warning("Add a supplier first."); Tab = "Suppliers"; return; }
        await OpenGrnAsync(new GoodsReceivedNote { SupplierId = Suppliers[0].Id, ReceivedDate = DateTime.Today });
    }

    [RelayCommand]
    private async Task ViewGrn(GoodsReceivedNote? grn)
    {
        if (grn is null) return;
        var lines = string.Join("\n", grn.Lines.Select(l => $"{l.QuantityReceived:0.##} × {l.Product?.Name}  @ {Formatting.Money(l.UnitCost)}" + (l.QuantityDamaged > 0 ? $"  ({l.QuantityDamaged:0.##} damaged)" : "")));
        await Ui.Dialogs.AlertAsync($"Delivery {grn.Number}",
            $"{grn.Supplier?.Name} · invoice {grn.SupplierInvoiceNumber}\nReceived {grn.ReceivedDate:d MMM yyyy}\n\n{lines}\n\nFreight {Formatting.Money(grn.FreightCost)} · Total {Formatting.Money(grn.Total)}");
    }

    private async Task OpenGrnAsync(GoodsReceivedNote grn)
    {
        if (!CanPost) { Ui.Toasts.Warning("You don't have permission to receive stock."); return; }
        var editor = new GrnEditorViewModel(Ui, _purchasing, _inventory, grn, Suppliers.ToList());
        await editor.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(editor)) await RunAsync(LoadAsync);
    }

    // ───────────── Suppliers ─────────────

    [RelayCommand] private Task NewSupplier() => EditSupplierAsync(new Supplier());
    [RelayCommand] private Task EditSupplier(Supplier? s) => s is null ? Task.CompletedTask : EditSupplierAsync(s);

    private async Task EditSupplierAsync(Supplier s)
    {
        var editor = new SupplierEditorViewModel(Ui, _purchasing, s);
        if (await Ui.Dialogs.ShowAsync(editor)) await RunAsync(LoadAsync);
    }
}

public sealed partial class OrderLineRow : ObservableObject
{
    private readonly Action _changed;
    public OrderLineRow(Action changed) => _changed = changed;

    public Guid? SourceLineId { get; init; }
    [ObservableProperty] private Product? _product;
    [ObservableProperty] private decimal _quantity = 1;
    [ObservableProperty] private decimal _unitCost;
    [ObservableProperty] private decimal _damaged;
    [ObservableProperty] private string _batch = "";
    [ObservableProperty] private DateTime? _expiry;

    public decimal LineTotal => Math.Round(Quantity * UnitCost, 2);
    public string OnHandText => Product is null ? "" : $"{Product.ContainersOnHand:0.#} in stock";

    partial void OnProductChanged(Product? oldValue, Product? newValue)
    {
        if (newValue is not null && (oldValue is not null || UnitCost == 0)) UnitCost = newValue.CostPrice;
        OnPropertyChanged(nameof(OnHandText));
        _changed();
    }

    partial void OnQuantityChanged(decimal value) { OnPropertyChanged(nameof(LineTotal)); _changed(); }
    partial void OnUnitCostChanged(decimal value) { OnPropertyChanged(nameof(LineTotal)); _changed(); }
}

public sealed partial class PurchaseOrderEditorViewModel : ServiceDialogViewModel
{
    private readonly PurchasingService _purchasing;
    private readonly InventoryService _inventory;
    private readonly PurchaseOrder _source;

    public PurchaseOrderEditorViewModel(UiContext ui, PurchasingService purchasing, InventoryService inventory, PurchaseOrder source, List<Supplier> suppliers) : base(ui)
    {
        _purchasing = purchasing;
        _inventory = inventory;
        _source = source;
        SupplierOptions = suppliers;
        Title = string.IsNullOrEmpty(source.Number) ? "New purchase order" : "Edit " + source.Number;
        Supplier = suppliers.FirstOrDefault(s => s.Id == source.SupplierId) ?? suppliers.FirstOrDefault();
        ExpectedDate = source.ExpectedDate;
        Notes = source.Notes;
    }

    public override double DialogWidth => 820;
    public List<Supplier> SupplierOptions { get; }
    public List<Product> Products { get; private set; } = new();
    public ObservableCollection<OrderLineRow> Lines { get; } = new();

    [ObservableProperty] private Supplier? _supplier;
    [ObservableProperty] private DateTime? _expectedDate;
    [ObservableProperty] private string _notes = "";

    public decimal Total => Lines.Sum(l => l.LineTotal);
    public string MinimumText => Supplier is { MinimumOrder: > 0 } s
        ? Total >= s.MinimumOrder ? $"Meets the {Formatting.Money(s.MinimumOrder)} minimum" : $"{Formatting.Money(s.MinimumOrder - Total)} short of the {Formatting.Money(s.MinimumOrder)} minimum order"
        : "";

    private void Totals() { OnPropertyChanged(nameof(Total)); OnPropertyChanged(nameof(MinimumText)); }

    partial void OnSupplierChanged(Supplier? value)
    {
        if (value is not null && string.IsNullOrEmpty(_source.Number)) ExpectedDate = DateTime.Today.AddDays(value.LeadTimeDays);
        Totals();
    }

    public async Task InitializeAsync()
    {
        Products = (await _inventory.GetProductsAsync()).OrderBy(p => p.Brand).ThenBy(p => p.Name).ToList();
        OnPropertyChanged(nameof(Products));
        foreach (var l in _source.Lines)
            Lines.Add(new OrderLineRow(Totals) { UnitCost = l.UnitCost, Product = Products.FirstOrDefault(p => p.Id == l.ProductId), Quantity = l.QuantityOrdered });
        Totals();
    }

    [RelayCommand] private void AddLine() { Lines.Add(new OrderLineRow(Totals) { Product = Products.FirstOrDefault(p => p.SupplierId == Supplier?.Id) ?? Products.FirstOrDefault() }); Totals(); }
    [RelayCommand] private void RemoveLine(OrderLineRow? l) { if (l is not null) { Lines.Remove(l); Totals(); } }

    [RelayCommand]
    private void AddLowStock()
    {
        var added = 0;
        foreach (var p in Products.Where(p => p.SupplierId == Supplier?.Id && p.IsLowStock && Lines.All(l => l.Product?.Id != p.Id)))
        {
            var qty = p.ReorderQuantity > 0 ? p.ReorderQuantity : Math.Max(1, Math.Ceiling((p.ReorderLevel * 2 - p.QuantityOnHand) / Math.Max(1, p.ContainerSize)));
            Lines.Add(new OrderLineRow(Totals) { UnitCost = p.CostPrice, Product = p, Quantity = qty });
            added++;
        }
        Totals();
        if (added == 0) Ui.Toasts.Info("Nothing from this supplier is low on stock.");
    }

    [RelayCommand]
    private async Task Save()
    {
        if (Supplier is null) { Ui.Toasts.Warning("Choose a supplier."); return; }
        var lines = Lines.Where(l => l.Product is not null && l.Quantity > 0).ToList();
        if (lines.Count == 0) { Ui.Toasts.Warning("Add at least one product."); return; }
        var po = new PurchaseOrder
        {
            Id = _source.Id, Number = _source.Number, SupplierId = Supplier.Id, OrderDate = _source.OrderDate, ExpectedDate = ExpectedDate, Notes = Notes.Trim(),
            Status = _source.Status,
            Lines = lines.Select(l => new PurchaseOrderLine { ProductId = l.Product!.Id, QuantityOrdered = l.Quantity, UnitCost = l.UnitCost }).ToList()
        };
        await RunAsync(async () =>
        {
            var saved = await _purchasing.SavePurchaseOrderAsync(po);
            Ui.Toasts.Success($"{saved.Number} saved");
            Close(true);
        });
    }
}

public sealed partial class GrnEditorViewModel : ServiceDialogViewModel
{
    private readonly PurchasingService _purchasing;
    private readonly InventoryService _inventory;
    private readonly GoodsReceivedNote _source;

    public GrnEditorViewModel(UiContext ui, PurchasingService purchasing, InventoryService inventory, GoodsReceivedNote source, List<Supplier> suppliers) : base(ui)
    {
        _purchasing = purchasing;
        _inventory = inventory;
        _source = source;
        SupplierOptions = suppliers;
        Title = source.PurchaseOrderId is null ? "Receive delivery" : $"Receive {source.PurchaseOrder?.Number}";
        Supplier = suppliers.FirstOrDefault(s => s.Id == source.SupplierId) ?? suppliers.FirstOrDefault();
        ReceivedDate = source.ReceivedDate;
    }

    public override double DialogWidth => 940;
    public bool FromOrder => _source.PurchaseOrderId is not null;
    public List<Supplier> SupplierOptions { get; }
    public List<Product> Products { get; private set; } = new();
    public ObservableCollection<OrderLineRow> Lines { get; } = new();

    [ObservableProperty] private Supplier? _supplier;
    [ObservableProperty] private DateTime _receivedDate;
    [ObservableProperty] private string _invoiceNumber = "";
    [ObservableProperty] private decimal _freight;
    [ObservableProperty] private string _notes = "";

    public decimal GoodsTotal => Lines.Sum(l => l.LineTotal);
    public decimal Total => GoodsTotal + Freight;
    private void Totals() { OnPropertyChanged(nameof(GoodsTotal)); OnPropertyChanged(nameof(Total)); }
    partial void OnFreightChanged(decimal value) => Totals();

    public async Task InitializeAsync()
    {
        Products = (await _inventory.GetProductsAsync()).OrderBy(p => p.Brand).ThenBy(p => p.Name).ToList();
        OnPropertyChanged(nameof(Products));
        foreach (var l in _source.Lines)
            Lines.Add(new OrderLineRow(Totals) { SourceLineId = l.PurchaseOrderLineId, UnitCost = l.UnitCost, Product = Products.FirstOrDefault(p => p.Id == l.ProductId), Quantity = l.QuantityReceived });
        if (Lines.Count == 0) AddLine();
        Totals();
    }

    [RelayCommand] private void AddLine() { Lines.Add(new OrderLineRow(Totals) { Product = Products.FirstOrDefault(p => p.SupplierId == Supplier?.Id) ?? Products.FirstOrDefault() }); Totals(); }
    [RelayCommand] private void RemoveLine(OrderLineRow? l) { if (l is not null) { Lines.Remove(l); Totals(); } }

    [RelayCommand]
    private async Task Post()
    {
        if (Supplier is null) { Ui.Toasts.Warning("Choose a supplier."); return; }
        var lines = Lines.Where(l => l.Product is not null && l.Quantity > 0).ToList();
        if (lines.Count == 0) { Ui.Toasts.Warning("Nothing received."); return; }
        if (!await Ui.Dialogs.ConfirmAsync("Post delivery", $"Add {lines.Sum(l => l.Quantity):0.##} items worth {Formatting.Money(Total)} to stock? Posting is final — fix mistakes later with a stock adjustment.", "Post to stock")) return;
        var grn = new GoodsReceivedNote
        {
            SupplierId = Supplier.Id, PurchaseOrderId = _source.PurchaseOrderId, ReceivedDate = ReceivedDate, SupplierInvoiceNumber = InvoiceNumber.Trim(),
            FreightCost = Freight, Notes = Notes.Trim(),
            Lines = lines.Select(l => new GrnLine
            {
                ProductId = l.Product!.Id, PurchaseOrderLineId = l.SourceLineId, QuantityReceived = l.Quantity, QuantityDamaged = l.Damaged,
                UnitCost = l.UnitCost, BatchNumber = l.Batch.Trim(), ExpiryDate = l.Expiry
            }).ToList()
        };
        await RunAsync(async () =>
        {
            var posted = await _purchasing.PostGrnAsync(grn);
            Ui.Toasts.Success($"{posted.Number} posted — stock updated");
            Close(true);
        });
    }
}

public sealed partial class SupplierEditorViewModel : ServiceDialogViewModel
{
    private readonly PurchasingService _purchasing;
    private readonly Supplier _source;

    public SupplierEditorViewModel(UiContext ui, PurchasingService purchasing, Supplier source) : base(ui)
    {
        _purchasing = purchasing;
        _source = source;
        Title = string.IsNullOrEmpty(source.Name) ? "New supplier" : source.Name;
        Name = source.Name; ContactPerson = source.ContactPerson; Phone = source.Phone; Email = source.Email; Address = source.Address;
        AccountNumber = source.AccountNumber; PaymentTerms = source.PaymentTerms; LeadTimeDays = source.LeadTimeDays; MinimumOrder = source.MinimumOrder;
        Notes = source.Notes; IsActive = source.IsActive;
    }

    public override double DialogWidth => 620;

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _contactPerson = "";
    [ObservableProperty] private string _phone = "";
    [ObservableProperty] private string _email = "";
    [ObservableProperty] private string _address = "";
    [ObservableProperty] private string _accountNumber = "";
    [ObservableProperty] private string _paymentTerms = "30 days";
    [ObservableProperty] private int _leadTimeDays = 5;
    [ObservableProperty] private decimal _minimumOrder;
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] private bool _isActive = true;

    [RelayCommand]
    private async Task Save()
    {
        var s = new Supplier
        {
            Id = _source.Id, Name = Name.Trim(), ContactPerson = ContactPerson.Trim(), Phone = Phone.Trim(), Email = Email.Trim(), Address = Address.Trim(),
            AccountNumber = AccountNumber.Trim(), PaymentTerms = PaymentTerms.Trim(), LeadTimeDays = LeadTimeDays, MinimumOrder = MinimumOrder,
            Notes = Notes.Trim(), IsActive = IsActive
        };
        await RunAsync(async () =>
        {
            await _purchasing.SaveSupplierAsync(s);
            Ui.Toasts.Success("Supplier saved");
            Close(true);
        });
    }
}
