using System.Collections.ObjectModel;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AetherSalon.Desktop.ViewModels;

public sealed record ServiceRow(Service Service, decimal BackbarCost)
{
    public decimal Margin => Service.Price - BackbarCost;
    public double MarginPercent => Service.Price == 0 ? 0 : (double)Math.Round(Margin / Service.Price * 100, 1);
    public double CostPercent => Math.Max(0, 100 - MarginPercent);
    public string CategoryName => Service.Category?.Name ?? "";
    public string CategoryColor => string.IsNullOrEmpty(Service.Color) ? Service.Category?.Color ?? "#8B6FD6" : Service.Color;
    public string TimingText => Service.ProcessingMinutes > 0
        ? $"{Service.DurationMinutes} min · {Service.ProcessingMinutes} min processing"
        : $"{Service.DurationMinutes} min";
}

public sealed record CategoryItem(ServiceCategory? Category, string Name, int Count)
{
    public string Color => Category?.Color ?? "#9A93A6";
}

/// <summary>Service menu: categories, pricing, timing (incl. processing gaps) and backbar recipes with live margins.</summary>
public sealed partial class ServicesViewModel : PageViewModel
{
    private readonly CatalogService _catalog;
    private List<ServiceRow> _all = new();

    public ServicesViewModel(UiContext ui, CatalogService catalog) : base(ui) => _catalog = catalog;

    public override string Title => "Services";
    public override string Subtitle => $"{_all.Count(r => r.Service.IsActive)} on the menu";

    public ObservableCollection<CategoryItem> Categories { get; } = new();
    public ObservableCollection<ServiceRow> Rows { get; } = new();

    [ObservableProperty] private CategoryItem? _category;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _showInactive;
    [ObservableProperty] private ServiceRow? _selected;

    public bool CanEdit => Can(Permissions.For(Permissions.Modules.Services, Permissions.Actions.Edit));
    public bool CanCreate => Can(Permissions.For(Permissions.Modules.Services, Permissions.Actions.Create));
    public decimal AverageMargin => Rows.Count == 0 ? 0 : Math.Round(Rows.Average(r => (decimal)r.MarginPercent), 1);
    public int AddOnCount => Rows.Count(r => r.Service.IsAddOn);
    public decimal AveragePrice => Rows.Count == 0 ? 0 : Math.Round(Rows.Average(r => r.Service.Price), 2);

    protected override async Task LoadAsync()
    {
        var services = await _catalog.GetServicesAsync(ShowInactive);
        _all = services.Select(s => new ServiceRow(s, Math.Round(s.ProductUsages.Sum(u => u.Quantity * (u.Product?.CostPerBaseUnit ?? 0)), 2))).ToList();
        var cats = await _catalog.GetCategoriesAsync();
        var keep = Category?.Category?.Id;
        Categories.Clear();
        Categories.Add(new CategoryItem(null, "All services", _all.Count));
        foreach (var c in cats) Categories.Add(new CategoryItem(c, c.Name, _all.Count(r => r.Service.CategoryId == c.Id)));
        _category = Categories.FirstOrDefault(c => c.Category?.Id == keep) ?? Categories[0];
        OnPropertyChanged(nameof(Category));
        Apply();
        OnPropertyChanged(nameof(Subtitle));
    }

    partial void OnCategoryChanged(CategoryItem? value) => Apply();
    partial void OnSearchChanged(string value) => Apply();
    partial void OnShowInactiveChanged(bool value) => _ = RunAsync(LoadAsync);

    private void Apply()
    {
        var q = _all.AsEnumerable();
        if (Category?.Category is { } c) q = q.Where(r => r.Service.CategoryId == c.Id);
        foreach (var term in Search.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            q = q.Where(r => r.Service.Name.Contains(term, StringComparison.OrdinalIgnoreCase) || r.Service.Code.Contains(term, StringComparison.OrdinalIgnoreCase));
        Rows.Clear();
        foreach (var r in q.OrderBy(r => r.Service.Category?.SortOrder).ThenBy(r => r.Service.SortOrder).ThenBy(r => r.Service.Name)) Rows.Add(r);
        OnPropertyChanged(nameof(AverageMargin));
        OnPropertyChanged(nameof(AddOnCount));
        OnPropertyChanged(nameof(AveragePrice));
    }

    [RelayCommand]
    private async Task AddService()
    {
        var s = new Service { CategoryId = Category?.Category?.Id ?? Categories.Skip(1).FirstOrDefault()?.Category?.Id ?? Guid.Empty, TaxRate = Ui.Settings.Current.DefaultTaxRate };
        await EditAsync(s, true);
    }

    [RelayCommand] private Task EditService(ServiceRow? row) => row is null ? Task.CompletedTask : EditAsync(row.Service, false);

    private async Task EditAsync(Service s, bool isNew)
    {
        var editor = new ServiceEditorViewModel(Ui, _catalog, s, isNew);
        await editor.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(editor)) await RunAsync(LoadAsync);
    }

    [RelayCommand]
    private async Task DuplicateService(ServiceRow? row)
    {
        if (row is null) return;
        var src = row.Service;
        var copy = new Service
        {
            Name = src.Name + " (copy)", Code = "", Description = src.Description, CategoryId = src.CategoryId, Price = src.Price, TaxRate = src.TaxRate,
            DurationMinutes = src.DurationMinutes, ProcessingOffsetMinutes = src.ProcessingOffsetMinutes, ProcessingMinutes = src.ProcessingMinutes,
            BufferMinutes = src.BufferMinutes, RebookIntervalDays = src.RebookIntervalDays, IsAddOn = src.IsAddOn, IsOnlineBookable = src.IsOnlineBookable,
            RequiresDeposit = src.RequiresDeposit, DepositAmount = src.DepositAmount, Color = src.Color,
            ProductUsages = src.ProductUsages.Select(u => new ServiceProductUsage { ProductId = u.ProductId, Product = u.Product, Quantity = u.Quantity }).ToList()
        };
        await EditAsync(copy, true);
    }

    [RelayCommand]
    private async Task DeleteService(ServiceRow? row)
    {
        if (row is null) return;
        if (!await Ui.Dialogs.ConfirmAsync("Remove service", $"Remove “{row.Service.Name}” from the menu? Past sales keep their history.", "Remove", danger: true)) return;
        await RunAsync(async () => { await _catalog.DeleteServiceAsync(row.Service.Id); await LoadAsync(); }, "Service removed");
    }

    [RelayCommand]
    private async Task AddCategory()
    {
        var name = await Ui.Dialogs.PromptAsync("New category", "Name the category (e.g. Colour, Treatments, Nails).", "", "Category name");
        if (string.IsNullOrWhiteSpace(name)) return;
        var palette = ThemeService.BrandPresets;
        await RunAsync(async () =>
        {
            await _catalog.SaveCategoryAsync(new ServiceCategory { Name = name.Trim(), Color = palette[Categories.Count % palette.Length].Hex, SortOrder = Categories.Count });
            await LoadAsync();
        }, "Category added");
    }

    [RelayCommand]
    private async Task RenameCategory(CategoryItem? item)
    {
        if (item?.Category is not { } c) return;
        var name = await Ui.Dialogs.PromptAsync("Rename category", "", c.Name, "Category name");
        if (string.IsNullOrWhiteSpace(name) || name == c.Name) return;
        await RunAsync(async () =>
        {
            await _catalog.SaveCategoryAsync(new ServiceCategory { Id = c.Id, Name = name.Trim(), Color = c.Color, Icon = c.Icon, SortOrder = c.SortOrder });
            await LoadAsync();
        });
    }

    [RelayCommand]
    private async Task RecolorCategory(CategoryItem? item)
    {
        if (item?.Category is not { } c) return;
        var presets = ThemeService.BrandPresets;
        var idx = Array.FindIndex(presets, p => p.Hex.Equals(c.Color, StringComparison.OrdinalIgnoreCase));
        var next = presets[(idx + 1) % presets.Length].Hex;
        await RunAsync(async () =>
        {
            await _catalog.SaveCategoryAsync(new ServiceCategory { Id = c.Id, Name = c.Name, Color = next, Icon = c.Icon, SortOrder = c.SortOrder });
            await LoadAsync();
        });
    }
}

/// <summary>Editable backbar recipe row.</summary>
public sealed partial class UsageRow : ObservableObject
{
    private readonly Action _changed;
    public UsageRow(Action changed) => _changed = changed;

    [ObservableProperty] private Product? _product;
    [ObservableProperty] private decimal _quantity;

    public string Unit => Product?.BaseUnit ?? "";
    public decimal Cost => Math.Round(Quantity * (Product?.CostPerBaseUnit ?? 0), 2);

    partial void OnProductChanged(Product? value) { OnPropertyChanged(nameof(Unit)); OnPropertyChanged(nameof(Cost)); _changed(); }
    partial void OnQuantityChanged(decimal value) { OnPropertyChanged(nameof(Cost)); _changed(); }
}

public sealed partial class ServiceEditorViewModel : ServiceDialogViewModel
{
    private readonly CatalogService _catalog;
    private readonly Service _source;
    private readonly bool _isNew;

    public ServiceEditorViewModel(UiContext ui, CatalogService catalog, Service source, bool isNew) : base(ui)
    {
        _catalog = catalog;
        _source = source;
        _isNew = isNew;
        Title = isNew ? "New service" : "Edit service";
        Name = source.Name; Code = source.Code; Description = source.Description; Price = source.Price; TaxPercent = source.TaxRate * 100;
        Duration = source.DurationMinutes; ProcessingOffset = source.ProcessingOffsetMinutes; Processing = source.ProcessingMinutes;
        Buffer = source.BufferMinutes; RebookDays = source.RebookIntervalDays; IsAddOn = source.IsAddOn; IsOnlineBookable = source.IsOnlineBookable;
        RequiresDeposit = source.RequiresDeposit; Deposit = source.DepositAmount; IsActive = source.IsActive; Color = source.Color;
    }

    public override double DialogWidth => 760;
    public List<ServiceCategory> CategoryOptions { get; private set; } = new();
    public List<Product> BackbarProducts { get; private set; } = new();
    public ObservableCollection<UsageRow> Usages { get; } = new();
    public IReadOnlyList<int> DurationChoices { get; } = new[] { 5, 10, 15, 20, 30, 45, 60, 75, 90, 105, 120, 150, 180, 210, 240, 300 };

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _code = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private ServiceCategory? _categoryChoice;
    [ObservableProperty] private decimal _price;
    [ObservableProperty] private decimal _taxPercent;
    [ObservableProperty] private int _duration = 30;
    [ObservableProperty] private int _processingOffset;
    [ObservableProperty] private int _processing;
    [ObservableProperty] private int _buffer;
    [ObservableProperty] private int _rebookDays = 42;
    [ObservableProperty] private bool _isAddOn;
    [ObservableProperty] private bool _isOnlineBookable = true;
    [ObservableProperty] private bool _requiresDeposit;
    [ObservableProperty] private decimal _deposit;
    [ObservableProperty] private bool _isActive = true;
    [ObservableProperty] private string _color = "";

    public decimal BackbarCost => Usages.Sum(u => u.Cost);
    public decimal Margin => Price - BackbarCost;
    public double MarginPercent => Price == 0 ? 0 : (double)Math.Round(Margin / Price * 100, 1);

    // Timeline proportions (star widths) for the visual: active | processing (free chair) | active | buffer
    public double ActiveBefore => Math.Max(0, Math.Min(ProcessingOffset, Duration));
    public double ProcessingPart => Math.Max(0, Math.Min(Processing, Duration - ActiveBefore));
    public double ActiveAfter => Math.Max(0, Duration - ActiveBefore - ProcessingPart);
    public double BufferPart => Math.Max(0, Buffer);
    public string TimelineText => Processing > 0
        ? $"Stylist busy {Duration - Processing} min · chair free for {Processing} min while colour processes (bookable for other clients)"
        : $"Stylist busy for {Duration} min" + (Buffer > 0 ? $" + {Buffer} min clean-up" : "");

    partial void OnDurationChanged(int value) => Timeline();
    partial void OnProcessingOffsetChanged(int value) => Timeline();
    partial void OnProcessingChanged(int value) => Timeline();
    partial void OnBufferChanged(int value) => Timeline();
    partial void OnPriceChanged(decimal value) => Costs();

    private void Timeline()
    {
        foreach (var n in new[] { nameof(ActiveBefore), nameof(ProcessingPart), nameof(ActiveAfter), nameof(BufferPart), nameof(TimelineText) }) OnPropertyChanged(n);
    }

    private void Costs()
    {
        OnPropertyChanged(nameof(BackbarCost));
        OnPropertyChanged(nameof(Margin));
        OnPropertyChanged(nameof(MarginPercent));
    }

    public async Task InitializeAsync()
    {
        CategoryOptions = await _catalog.GetCategoriesAsync();
        BackbarProducts = (await Ui.Get<InventoryService>().GetProductsAsync()).Where(p => p.IsBackbar).OrderBy(p => p.Brand).ThenBy(p => p.Name).ToList();
        OnPropertyChanged(nameof(CategoryOptions));
        OnPropertyChanged(nameof(BackbarProducts));
        CategoryChoice = CategoryOptions.FirstOrDefault(c => c.Id == _source.CategoryId) ?? CategoryOptions.FirstOrDefault();
        foreach (var u in _source.ProductUsages)
            Usages.Add(new UsageRow(Costs) { Product = BackbarProducts.FirstOrDefault(p => p.Id == u.ProductId), Quantity = u.Quantity });
        Costs();
    }

    [RelayCommand] private void AddUsage() { Usages.Add(new UsageRow(Costs) { Product = BackbarProducts.FirstOrDefault() }); Costs(); }
    [RelayCommand] private void RemoveUsage(UsageRow? row) { if (row is not null) { Usages.Remove(row); Costs(); } }

    [RelayCommand]
    private async Task Save()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Ui.Toasts.Warning("Name the service."); return; }
        if (CategoryChoice is null) { Ui.Toasts.Warning("Choose a category (add one first if the list is empty)."); return; }
        if (Duration <= 0) { Ui.Toasts.Warning("Duration must be more than zero."); return; }
        var s = new Service
        {
            Id = _isNew ? Guid.NewGuid() : _source.Id, Name = Name.Trim(), Code = Code.Trim(), Description = Description.Trim(), CategoryId = CategoryChoice.Id,
            Price = Price, TaxRate = TaxPercent / 100, DurationMinutes = Duration, ProcessingOffsetMinutes = Processing > 0 ? ProcessingOffset : 0,
            ProcessingMinutes = Processing, BufferMinutes = Buffer, RebookIntervalDays = RebookDays, IsAddOn = IsAddOn, IsOnlineBookable = IsOnlineBookable,
            RequiresDeposit = RequiresDeposit, DepositAmount = RequiresDeposit ? Deposit : 0, IsActive = IsActive, SortOrder = _source.SortOrder, Color = Color ?? "",
            ProductUsages = Usages.Where(u => u.Product is not null && u.Quantity > 0).Select(u => new ServiceProductUsage { ProductId = u.Product!.Id, Quantity = u.Quantity }).ToList()
        };
        await RunAsync(async () =>
        {
            await _catalog.SaveServiceAsync(s);
            Ui.Toasts.Success(_isNew ? $"{s.Name} added to the menu" : "Service saved");
            Close(true);
        });
    }
}
