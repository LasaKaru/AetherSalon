using AetherSalon.Domain.Common;

namespace AetherSalon.Domain.Security;

public class Role : Entity
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>System roles (Owner) cannot be deleted or stripped of permissions.</summary>
    public bool IsSystem { get; set; }

    /// <summary>Which dashboard layout the role lands on after login.</summary>
    public string DashboardKind { get; set; } = DashboardKinds.Business;

    public List<string> Permissions { get; set; } = new();

    public bool Has(string permission) => IsSystem || Permissions.Contains(permission);
}

public static class DashboardKinds
{
    public const string Business = "Business";
    public const string FrontDesk = "FrontDesk";
    public const string Stylist = "Stylist";
}

public static class DefaultRoles
{
    public const string Owner = "Owner";
    public const string Manager = "Manager";
    public const string Receptionist = "Receptionist";
    public const string SeniorStylist = "Senior Stylist";
    public const string Stylist = "Stylist";
    public const string Assistant = "Assistant";

    public static IEnumerable<Role> Create()
    {
        var all = Security.Permissions.All.ToList();
        string P(string m, string a) => Security.Permissions.For(m, a);

        yield return new Role
        {
            Name = Owner, IsSystem = true, Description = "Full access to everything",
            DashboardKind = DashboardKinds.Business, Permissions = all
        };

        yield return new Role
        {
            Name = Manager, Description = "Runs the floor; everything except roles & database settings",
            DashboardKind = DashboardKinds.Business,
            Permissions = all.Where(p => p != Security.Permissions.SettingsRoles).ToList()
        };

        yield return new Role
        {
            Name = Receptionist, Description = "Front desk: bookings, checkout, clients",
            DashboardKind = DashboardKinds.FrontDesk,
            Permissions = new()
            {
                P("Dashboard", "View"),
                P("Calendar", "View"), P("Calendar", "Create"), P("Calendar", "Edit"), P("Calendar", "Delete"),
                Security.Permissions.CalendarManageOthers,
                P("Checkout", "View"), P("Checkout", "Create"), P("Checkout", "Edit"),
                P("Clients", "View"), P("Clients", "Create"), P("Clients", "Edit"), Security.Permissions.ClientsViewContact,
                P("Services", "View"), P("Inventory", "View"),
                P("Marketing", "View"), P("Marketing", "Create"),
                P("CashUp", "View"), P("CashUp", "Create"), P("Expenses", "View"), P("Expenses", "Create")
            }
        };

        var stylistBase = new List<string>
        {
            P("Dashboard", "View"),
            P("Calendar", "View"), P("Calendar", "Create"), P("Calendar", "Edit"),
            P("Checkout", "View"), P("Checkout", "Create"),
            P("Clients", "View"), P("Clients", "Edit"),
            P("Services", "View"), P("Inventory", "View"), P("Reports", "View")
        };

        yield return new Role
        {
            Name = SeniorStylist, Description = "Senior stylist: own column, clients & formulas, own reports",
            DashboardKind = DashboardKinds.Stylist,
            Permissions = stylistBase.Concat(new[] { P("Clients", "Create"), Security.Permissions.ClientsViewContact }).ToList()
        };

        yield return new Role
        {
            Name = Stylist, Description = "Stylist / barber / therapist: own column and own figures",
            DashboardKind = DashboardKinds.Stylist, Permissions = stylistBase
        };

        yield return new Role
        {
            Name = Assistant, Description = "Assistant: can see the book and client cards",
            DashboardKind = DashboardKinds.Stylist,
            Permissions = new() { P("Dashboard", "View"), P("Calendar", "View"), P("Clients", "View") }
        };
    }
}
