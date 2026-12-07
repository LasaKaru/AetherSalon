using AetherSalon.Desktop.Services;
namespace AetherSalon.Desktop.ViewModels;
public sealed class CheckoutViewModel(UiContext ui) : PageViewModel(ui) { public override string Title => "Checkout"; public bool HasLines => false; }
public sealed class ClientsViewModel(UiContext ui) : PageViewModel(ui) { public override string Title => "Clients"; }
public sealed class StaffViewModel(UiContext ui) : PageViewModel(ui) { public override string Title => "Staff"; }
public sealed class ServicesViewModel(UiContext ui) : PageViewModel(ui) { public override string Title => "Services"; }
public sealed class InventoryViewModel(UiContext ui) : PageViewModel(ui) { public override string Title => "Inventory"; }
public sealed class PurchasingViewModel(UiContext ui) : PageViewModel(ui) { public override string Title => "Purchasing"; }
public sealed class MarketingViewModel(UiContext ui) : PageViewModel(ui) { public override string Title => "Marketing"; }
public sealed class ReportsViewModel(UiContext ui) : PageViewModel(ui) { public override string Title => "Reports"; }
public sealed class CashUpViewModel(UiContext ui) : PageViewModel(ui) { public override string Title => "Cash up"; }
public sealed class SettingsViewModel(UiContext ui) : PageViewModel(ui) { public override string Title => "Settings"; }
