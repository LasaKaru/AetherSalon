namespace AetherSalon.Domain.Security;

/// <summary>
/// Granular permission catalogue. Every permission is a string "Module.Action" so roles can be
/// stored as simple lists and new modules can be added without schema changes.
/// </summary>
public static class Permissions
{
    public static class Actions
    {
        public const string View = "View";
        public const string Create = "Create";
        public const string Edit = "Edit";
        public const string Delete = "Delete";
    }

    public static class Modules
    {
        public const string Dashboard = "Dashboard";
        public const string Calendar = "Calendar";
        public const string Checkout = "Checkout";
        public const string Clients = "Clients";
        public const string Staff = "Staff";
        public const string Services = "Services";
        public const string Inventory = "Inventory";
        public const string Purchasing = "Purchasing";
        public const string Marketing = "Marketing";
        public const string Reports = "Reports";
        public const string CashUp = "CashUp";
        public const string Expenses = "Expenses";
        public const string Settings = "Settings";
    }

    // Special (non-CRUD) permissions
    public const string CheckoutDiscount = "Checkout.Discount";
    public const string CheckoutVoid = "Checkout.Void";
    public const string CheckoutRefund = "Checkout.Refund";
    public const string CalendarManageOthers = "Calendar.ManageOthers";
    public const string ClientsViewContact = "Clients.ViewContact";
    public const string ClientsExport = "Clients.Export";
    public const string ReportsViewAll = "Reports.ViewAll";
    public const string ReportsExport = "Reports.Export";
    public const string StaffViewPay = "Staff.ViewPay";
    public const string InventoryAdjust = "Inventory.Adjust";
    public const string PurchasingPostGrn = "Purchasing.PostGrn";
    public const string SettingsRoles = "Settings.Roles";
    public const string SettingsAuditLog = "Settings.AuditLog";

    public static readonly string[] CrudModules =
    {
        Modules.Dashboard, Modules.Calendar, Modules.Checkout, Modules.Clients, Modules.Staff,
        Modules.Services, Modules.Inventory, Modules.Purchasing, Modules.Marketing, Modules.Reports,
        Modules.CashUp, Modules.Expenses, Modules.Settings
    };

    public static readonly string[] CrudActions = { Actions.View, Actions.Create, Actions.Edit, Actions.Delete };

    public static readonly string[] Special =
    {
        CheckoutDiscount, CheckoutVoid, CheckoutRefund, CalendarManageOthers, ClientsViewContact,
        ClientsExport, ReportsViewAll, ReportsExport, StaffViewPay, InventoryAdjust, PurchasingPostGrn,
        SettingsRoles, SettingsAuditLog
    };

    public static string For(string module, string action) => $"{module}.{action}";

    public static IReadOnlyList<string> All { get; } =
        CrudModules.SelectMany(m => CrudActions.Select(a => For(m, a))).Concat(Special).ToArray();
}
