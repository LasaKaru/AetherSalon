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

public sealed record StockRow(Product Product)
{
    public string DisplayName => string.IsNullOrEmpty(Product.Brand) ? Product.Name : $"{Product.Brand} · {Product.Name}";
    public string OnHandText => Product.ContainerSize == 1
        ? $"{Product.QuantityOnHand:0.##} {Product.BaseUnit}"
        : $"{Product.ContainersOnHand:0.#} × {Product.ContainerSize:0.##}{Product.BaseUnit}";
    /// <summary>0–1 fill of the level bar: on-hand against twice the reorder level.</summary>
    public double Level => Product.ReorderLevel <= 0 ? 1 : (double)Math.Clamp(Product.QuantityOnHand / (Product.ReorderLevel * 2), 0, 1);
    public double LevelRest => 1 - Level;
    public bool IsLow => Product.IsLowStock;
    public bool IsOut => Product.QuantityOnHand <= 0;
}

public sealed partial class SuggestionRow : ObservableObject
{
    public SuggestionRow(ReorderSuggestion s) { Suggestion = s; IsSelected = s.Product.SupplierId is not null; Containers = s.SuggestedContainers; }
    public ReorderSuggestion Suggestion { get; }
    public string Name => $"{Suggestion.Product.Brand} {Suggestion.Product.Name}".Trim();
    public string SupplierName => Suggestion.Product.Supplier?.Name ?? "No supplier set";
    public bool HasSupplier => Suggestion.Product.SupplierId is not null;
    public string DaysLeftText => Suggestion.DaysOfStockLeft is { } d ? d <= 0 ? "Out now" : $"{d} days" : "—";
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private decimal _containers;
}

public sealed partial class CountRow : ObservableObject
{
    public CountRow(Product p) { Product = p; Counted = Math.Round(p.ContainersOnHand, 2); }
    public Product Product { get; }
    public string Name => $"{Product.Brand} {Product.Name}".Trim();
    public decimal Expected => Math.Round(Product.ContainersOnHand, 2);
    [ObservableProperty] private decimal _counted;
    public decimal Variance => Counted - Expected;
    public decimal VarianceValue => Math.Round(Variance * Product.CostPrice, 2);
    public bool HasVariance => Variance != 0;
    partial void OnCountedChanged(decimal value) { OnPropertyChanged(nameof(Variance)); OnPropertyChanged(nameof(VarianceValue)); OnPropertyChanged(nameof(HasVariance)); }
}

/// <summary>Retail and backbar stock: levels, adjustments, stock takes, reorder advice and movement history.</summary>
public sealed partial class InventoryViewModel : PageViewModel
{
    private readonly InventoryService _inventory;
    private readonly PurchasingService _purchasing;
    private List<Product> _products = new();

    public InventoryViewModel(UiContext ui, InventoryService inventory, PurchasingService purchasing) : base(ui)
    {
        _inventory = inventory;
        _purchasing = purchasing;
    }

    public override string Title => "Inventory";
    public override string Subtitle => Valuation is null ? "" : $"{Valuation.SkuCount} products · {Valuation.LowStockCount} low";

    public IReadOnlyList<string> Tabs { get; } = new[] { "Stock", "Reorder", "Stock take", "Movements" };
    public IReadOnlyList<string> Kinds { get; } = new[] { "All", "Retail", "Backbar" };

    public ObservableCollection<StockRow> Rows { get; } = new();
    public ObservableCollection<SuggestionRow> Suggestions { get; } = new();
    public ObservableCollection<CountRow> Counts { get; } = new();
    public ObservableCollection<StockMovement> Movements { get; } = new();
    public List<Product> ProductFilter { get; private set; } = new();

    [ObservableProperty] private string _tab = "Stock";
    [ObservableProperty] private string _kind = "All";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _lowOnly;
    [ObservableProperty] private bool _showInactive;
    [ObservableProperty] private InventoryValuation? _valuation;
    [ObservableProperty] private StockRow? _selected;
    [ObservableProperty] private Product? _movementProduct;
    [ObservableProperty] private DateTime _movementFrom = DateTime.Today.AddDays(-30);
    [ObservableProperty] private DateTime _movementTo = DateTime.Today;
    [ObservableProperty] private string _countFilter = "";
    [ObservableProperty] private string _countReference = "";

    public bool CanAdjust => Can(Permissions.InventoryAdjust);
    public bool CanEdit => Can(Permissions.For(Permissions.Modules.Inventory, Permissions.Actions.Edit));
    public bool CanCreate => Can(Permissions.For(Permissions.Modules.Inventory, Permissions.Actions.Create));
    public bool CanOrder => Can(Permissions.For(Permissions.Modules.Purchasing, Permissions.Actions.Create));
    public decimal SelectedSuggestionTotal => Suggestions.Where(s => s.IsSelected).Sum(s => Math.Round(s.Containers * s.Suggestion.Product.CostPrice, 2));
    public decimal CountVarianceValue => Counts.Sum(c => c.VarianceValue);
    public int CountVarianceLines => Counts.Count(c => c.HasVariance);

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        if (parameter is "lowstock") { Tab = "Stock"; _lowOnly = true; OnPropertyChanged(nameof(LowOnly)); }
        await base.OnNavigatedToAsync(parameter);
    }

    protected override async Task LoadAsync()
    {
        _products = await _inventory.GetProductsAsync(null, null, ShowInactive);
        Valuation = await _inventory.GetValuationAsync();
        ProductFilter = _products.OrderBy(p => p.Name).ToList();
        ProductFilter.Insert(0, new Product { Id = Guid.Empty, Name = "All products" });
        OnPropertyChanged(nameof(ProductFilter));
        MovementProduct ??= ProductFilter[0];
        Apply();
        await LoadTabAsync();
        OnPropertyChanged(nameof(Subtitle));
    }

    partial void OnTabChanged(string value) => _ = RunAsync(LoadTabAsync);
    partial void OnKindChanged(string value) => Apply();
    partial void OnSearchChanged(string value) => Apply();
    partial void OnLowOnlyChanged(bool value) => Apply();
    partial void OnShowInactiveChanged(bool value) => _ = RunAsync(LoadAsync);
    partial void OnMovementProductChanged(Product? value) { if (Tab == "Movements") _ = RunAsync(LoadMovementsAsync); }
    partial void OnMovementFromChanged(DateTime value) { if (Tab == "Movements") _ = RunAsync(LoadMovementsAsync); }
    partial void OnMovementToChanged(DateTime value) { if (Tab == "Movements") _ = RunAsync(LoadMovementsAsync); }
    partial void OnCountFilterChanged(string value) => BuildCounts();

    private IEnumerable<Product> Filtered(string kind, string search)
    {
        var q = _products.AsEnumerable();
        q = kind switch
        {
            "Retail" => q.Where(p => p.IsSellable),
            "Backbar" => q.Where(p => p.IsBackbar),
            _ => q
        };
        foreach (var t in search.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            q = q.Where(p => p.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || p.Brand.Contains(t, StringComparison.OrdinalIgnoreCase)
                             || p.Sku.Contains(t, StringComparison.OrdinalIgnoreCase) || p.Barcode == t || p.Category.Contains(t, StringComparison.OrdinalIgnoreCase));
        return q;
    }

    private void Apply()
    {
        var q = Filtered(Kind, Search);
        if (LowOnly) q = q.Where(p => p.IsLowStock);
        Rows.Clear();
        foreach (var p in q.OrderBy(p => p.IsLowStock ? 0 : 1).ThenBy(p => p.Brand).ThenBy(p => p.Name)) Rows.Add(new StockRow(p));
    }

    private Task LoadTabAsync() => Tab switch
    {
        "Reorder" => LoadSuggestionsAsync(),
        "Movements" => LoadMovementsAsync(),
        "Stock take" => Sync(BuildCounts),
        _ => Task.CompletedTask
    };

    private async Task LoadSuggestionsAsync()
    {
        var list = await _inventory.GetReorderSuggestionsAsync();
        foreach (var s in Suggestions) s.PropertyChanged -= SuggestionChanged;
        Suggestions.Clear();
        foreach (var s in list)
        {
            var row = new SuggestionRow(s);
            row.PropertyChanged += SuggestionChanged;
            Suggestions.Add(row);
        }
        OnPropertyChanged(nameof(SelectedSuggestionTotal));
    }

    private void SuggestionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => OnPropertyChanged(nameof(SelectedSuggestionTotal));

    private async Task LoadMovementsAsync()
    {
        var id = MovementProduct?.Id is { } g && g != Guid.Empty ? g : (Guid?)null;
        var list = await _inventory.GetMovementsAsync(id, MovementFrom.Date, MovementTo.Date.AddDays(1));
        Movements.Clear();
        foreach (var m in list) Movements.Add(m);
    }

    private static Task Sync(Action a) { a(); return Task.CompletedTask; }

    private void BuildCounts()
    {
        {
            foreach (var c in Counts) c.PropertyChanged -= CountChanged;
            Counts.Clear();
            foreach (var p in Filtered("All", CountFilter).Where(p => p.IsActive).OrderBy(p => p.Category).ThenBy(p => p.Brand).ThenBy(p => p.Name))
            {
                var row = new CountRow(p);
                row.PropertyChanged += CountChanged;
                Counts.Add(row);
            }
            if (string.IsNullOrEmpty(CountReference)) CountReference = $"Count {DateTime.Today:d MMM yyyy}";
            CountChanged(null, new System.ComponentModel.PropertyChangedEventArgs(null));
        }
    }

    private void CountChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CountVarianceValue));
        OnPropertyChanged(nameof(CountVarianceLines));
    }

    // ───────────── Commands ─────────────

    [RelayCommand]
    private async Task AddProduct()
    {
        var p = new Product { Kind = Kind == "Backbar" ? ProductKind.Backbar : ProductKind.Retail, TaxRate = Ui.Settings.Current.DefaultTaxRate };
        if (p.Kind == ProductKind.Backbar) { p.BaseUnit = "ml"; p.ContainerSize = 1000; }
        await EditAsync(p, true);
    }

    [RelayCommand] private Task EditProduct(StockRow? row) => row is null ? Task.CompletedTask : EditAsync(row.Product, false);

    private async Task EditAsync(Product p, bool isNew)
    {
        var editor = new ProductEditorViewModel(Ui, _inventory, _purchasing, p, isNew);
        await editor.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(editor)) await RunAsync(LoadAsync);
    }

    [RelayCommand]
    private async Task Adjust(StockRow? row)
    {
        if (row is null) return;
        if (!CanAdjust) { Ui.Toasts.Warning("You don't have permission to adjust stock."); return; }
        var dlg = new StockAdjustViewModel(Ui, _inventory, row.Product);
        if (await Ui.Dialogs.ShowAsync(dlg)) await RunAsync(LoadAsync);
    }

    [RelayCommand]
    private void History(StockRow? row)
    {
        if (row is null) return;
        MovementProduct = ProductFilter.FirstOrDefault(p => p.Id == row.Product.Id);
        Tab = "Movements";
    }

    [RelayCommand]
    private async Task CreateOrders()
    {
        var picked = Suggestions.Where(s => s.IsSelected && s.HasSupplier && s.Containers > 0)
            .Select(s => s.Suggestion with { SuggestedContainers = s.Containers }).ToList();
        if (picked.Count == 0) { Ui.Toasts.Warning("Tick the products to order (they need a supplier)."); return; }
        await RunAsync(async () =>
        {
            var pos = await _purchasing.CreateFromSuggestionsAsync(picked);
            Ui.Toasts.Success($"{pos.Count} draft purchase order{(pos.Count == 1 ? "" : "s")} created");
            await Ui.Navigator.NavigateAsync<PurchasingViewModel>("orders");
        });
    }

    [RelayCommand]
    private void SelectAllSuggestions()
    {
        var all = Suggestions.All(s => s.IsSelected || !s.HasSupplier);
        foreach (var s in Suggestions.Where(s => s.HasSupplier)) s.IsSelected = !all;
    }

    [RelayCommand]
    private async Task PostCount()
    {
        if (!CanAdjust) { Ui.Toasts.Warning("You don't have permission to post stock takes."); return; }
        var changed = Counts.Where(c => c.HasVariance).ToList();
        if (changed.Count == 0) { Ui.Toasts.Info("Everything matches — nothing to post."); return; }
        if (!await Ui.Dialogs.ConfirmAsync("Post stock take", $"{changed.Count} products differ, worth {Formatting.Money(CountVarianceValue)} at cost. Update stock to the counted quantities?", "Post count")) return;
        await RunAsync(async () =>
        {
            var variance = await _inventory.PostStockTakeAsync(changed.Select(c => new StockCountLine(c.Product.Id, c.Counted)), CountReference);
            CountReference = "";
            await LoadAsync();
            Ui.Toasts.Success($"Stock take posted · variance {Formatting.Money(variance)}");
        });
    }

    [RelayCommand]
    private async Task Scan()
    {
        var code = await Ui.Dialogs.PromptAsync("Scan barcode", "Scan or type a barcode to find the product.", "", "Barcode");
        if (string.IsNullOrWhiteSpace(code)) return;
        var p = await _inventory.FindByBarcodeAsync(code.Trim());
        if (p is null) { Ui.Toasts.Warning("No product with that barcode."); return; }
        Tab = "Stock"; Kind = "All"; LowOnly = false; Search = p.Sku.Length > 0 ? p.Sku : p.Name;
        Selected = Rows.FirstOrDefault(r => r.Product.Id == p.Id);
    }
}

/// <summary>Manual stock adjustment (wastage, breakage, found stock, returns).</summary>
public sealed partial class StockAdjustViewModel : ServiceDialogViewModel
{
    private readonly InventoryService _inventory;

    public StockAdjustViewModel(UiContext ui, InventoryService inventory, Product product) : base(ui)
    {
        _inventory = inventory;
        Product = product;
        Title = "Adjust stock";
        Unit = product.ContainerSize == 1 ? product.BaseUnit : "containers";
    }

    public override double DialogWidth => 520;
    public Product Product { get; }
    public IReadOnlyList<StockMovementType> Types { get; } = new[] { StockMovementType.Adjustment, StockMovementType.Wastage, StockMovementType.Return };
    public IReadOnlyList<string> Units => Product.ContainerSize == 1 ? new[] { Product.BaseUnit } : new[] { "containers", Product.BaseUnit };
    public IReadOnlyList<string> Reasons { get; } = new[] { "Damaged", "Expired", "Used for training", "Found in storage", "Counting error", "Returned to supplier", "Staff use" };

    [ObservableProperty] private StockMovementType _type = StockMovementType.Adjustment;
    [ObservableProperty] private decimal _quantity;
    [ObservableProperty] private string _unit;
    [ObservableProperty] private string _reason = "";

    private decimal BaseQuantity => Unit == "containers" ? Quantity * Product.ContainerSize : Quantity;
    public string Preview
    {
        get
        {
            var q = Type is StockMovementType.Wastage or StockMovementType.Return ? -Math.Abs(BaseQuantity) : BaseQuantity;
            return $"{Product.QuantityOnHand:0.##} → {Product.QuantityOnHand + q:0.##} {Product.BaseUnit}";
        }
    }

    partial void OnTypeChanged(StockMovementType value) => OnPropertyChanged(nameof(Preview));
    partial void OnQuantityChanged(decimal value) => OnPropertyChanged(nameof(Preview));
    partial void OnUnitChanged(string value) => OnPropertyChanged(nameof(Preview));

    [RelayCommand]
    private async Task Save()
    {
        if (Quantity == 0) { Ui.Toasts.Warning("Enter a quantity (negative to remove stock)."); return; }
        if (string.IsNullOrWhiteSpace(Reason)) { Ui.Toasts.Warning("Give a reason."); return; }
        var qty = Type is StockMovementType.Wastage or StockMovementType.Return ? -Math.Abs(BaseQuantity) : BaseQuantity;
        await RunAsync(async () =>
        {
            await _inventory.AdjustAsync(Product.Id, qty, Type, Reason.Trim());
            Ui.Toasts.Success("Stock updated");
            Close(true);
        });
    }
}

public sealed partial class ProductEditorViewModel : ServiceDialogViewModel
{
    private readonly InventoryService _inventory;
    private readonly PurchasingService _purchasing;
    private readonly Product _source;
    private readonly bool _isNew;

    public ProductEditorViewModel(UiContext ui, InventoryService inventory, PurchasingService purchasing, Product source, bool isNew) : base(ui)
    {
        _inventory = inventory;
        _purchasing = purchasing;
        _source = source;
        _isNew = isNew;
        Title = isNew ? "New product" : "Edit product";
        Name = source.Name; Brand = source.Brand; Category = source.Category; Sku = source.Sku; Barcode = source.Barcode; Kind = source.Kind;
        BaseUnit = source.BaseUnit; ContainerSize = source.ContainerSize; CostPrice = source.CostPrice; RetailPrice = source.RetailPrice;
        TaxPercent = source.TaxRate * 100; ReorderLevel = source.ReorderLevel; ReorderQuantity = source.ReorderQuantity; IsActive = source.IsActive;
        OpeningStock = 0;
    }

    public override double DialogWidth => 700;
    public bool IsNew => _isNew;
    public Array KindOptions { get; } = Enum.GetValues(typeof(ProductKind));
    public IReadOnlyList<string> UnitOptions { get; } = new[] { "pcs", "ml", "g", "oz" };
    public List<Supplier> Suppliers { get; private set; } = new();
    public List<string> CategoryOptions { get; private set; } = new();

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _brand = "";
    [ObservableProperty] private string _category = "";
    [ObservableProperty] private string _sku = "";
    [ObservableProperty] private string _barcode = "";
    [ObservableProperty] private ProductKind _kind;
    [ObservableProperty] private string _baseUnit = "pcs";
    [ObservableProperty] private decimal _containerSize = 1;
    [ObservableProperty] private decimal _costPrice;
    [ObservableProperty] private decimal _retailPrice;
    [ObservableProperty] private decimal _taxPercent;
    [ObservableProperty] private decimal _reorderLevel;
    [ObservableProperty] private decimal _reorderQuantity;
    [ObservableProperty] private Supplier? _supplier;
    [ObservableProperty] private bool _isActive = true;
    [ObservableProperty] private decimal _openingStock;

    public bool IsSellable => Kind is ProductKind.Retail or ProductKind.Both;
    public string MarkupText => CostPrice <= 0 || RetailPrice <= 0 ? "" :
        $"Margin {(RetailPrice / (1 + (Ui.Settings.Current.PricesIncludeTax ? TaxPercent / 100 : 0)) - CostPrice) / Math.Max(0.01m, RetailPrice) * 100:0}% · markup ×{RetailPrice / CostPrice:0.0}";
    public string CostPerUnitText => ContainerSize <= 0 ? "" : $"{Formatting.Money(CostPrice / ContainerSize)} per {BaseUnit}";

    partial void OnKindChanged(ProductKind value) => OnPropertyChanged(nameof(IsSellable));
    partial void OnCostPriceChanged(decimal value) { OnPropertyChanged(nameof(MarkupText)); OnPropertyChanged(nameof(CostPerUnitText)); }
    partial void OnRetailPriceChanged(decimal value) => OnPropertyChanged(nameof(MarkupText));
    partial void OnContainerSizeChanged(decimal value) => OnPropertyChanged(nameof(CostPerUnitText));
    partial void OnBaseUnitChanged(string value) => OnPropertyChanged(nameof(CostPerUnitText));

    public async Task InitializeAsync()
    {
        Suppliers = await _purchasing.GetSuppliersAsync();
        Suppliers.Insert(0, new Supplier { Id = Guid.Empty, Name = "No supplier" });
        CategoryOptions = (await _inventory.GetProductsAsync(null, null, true)).Select(p => p.Category).Where(c => c.Length > 0).Distinct().OrderBy(c => c).ToList();
        OnPropertyChanged(nameof(Suppliers));
        OnPropertyChanged(nameof(CategoryOptions));
        Supplier = Suppliers.FirstOrDefault(s => s.Id == _source.SupplierId) ?? Suppliers[0];
    }

    [RelayCommand]
    private async Task Save()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Ui.Toasts.Warning("Name the product."); return; }
        var p = new Product
        {
            Id = _isNew ? Guid.NewGuid() : _source.Id, Name = Name.Trim(), Brand = Brand.Trim(), Category = (Category ?? "").Trim(), Sku = Sku.Trim(), Barcode = Barcode.Trim(),
            Kind = Kind, BaseUnit = BaseUnit, ContainerSize = ContainerSize, CostPrice = CostPrice, RetailPrice = IsSellable ? RetailPrice : 0,
            TaxRate = TaxPercent / 100, ReorderLevel = ReorderLevel, ReorderQuantity = ReorderQuantity,
            SupplierId = Supplier?.Id is { } sid && sid != Guid.Empty ? sid : null, IsActive = IsActive, ImagePath = _source.ImagePath,
            QuantityOnHand = _isNew ? OpeningStock * ContainerSize : _source.QuantityOnHand
        };
        await RunAsync(async () =>
        {
            await _inventory.SaveProductAsync(p);
            Ui.Toasts.Success(_isNew ? $"{p.Name} added" : "Product saved");
            Close(true);
        });
    }
}
