using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Services;
using AetherSalon.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Reporting;

using Row = IReadOnlyDictionary<string, object?>;

public interface IReportDataSource
{
    string Key { get; }
    string Name { get; }
    string Description { get; }
    IReadOnlyList<ReportField> Fields { get; }
    Task<IReadOnlyList<Row>> LoadAsync(IAppDbContext db, DateTime from, DateTime to, Guid? restrictToStaffId, CancellationToken ct);
}

internal static class F
{
    public static ReportField Text(string key, string label) => new(key, label, FieldType.Text);
    public static ReportField Date(string key, string label) => new(key, label, FieldType.Date);
    public static ReportField Int(string key, string label, AggregateFunction agg = AggregateFunction.None) => new(key, label, FieldType.Integer, agg);
    public static ReportField Num(string key, string label) => new(key, label, FieldType.Number);
    public static ReportField Money(string key, string label) => new(key, label, FieldType.Money);
    public static ReportField Pct(string key, string label) => new(key, label, FieldType.Percent, AggregateFunction.Average);

    public static string LineType(TicketLineType t) => t switch
    {
        TicketLineType.Service => "Service",
        TicketLineType.Product => "Retail",
        TicketLineType.GiftCardSale => "Gift card",
        TicketLineType.PackageSale => "Package",
        TicketLineType.MembershipSale => "Membership",
        _ => "Fee"
    };

    public static string Week(DateTime d) => $"{d:yyyy}-W{System.Globalization.ISOWeek.GetWeekOfYear(d):00}";
}

public sealed class SalesDataSource : IReportDataSource
{
    public string Key => "sales";
    public string Name => "Sales (line items)";
    public string Description => "Every service, product, package and gift card sold on paid tickets.";
    public IReadOnlyList<ReportField> Fields { get; } = new[]
    {
        F.Date("Date", "Date"), F.Text("Month", "Month"), F.Text("Week", "Week"), F.Text("Weekday", "Weekday"), F.Int("Hour", "Hour"),
        F.Text("Ticket", "Ticket"), F.Text("Client", "Client"), F.Text("Staff", "Staff"), F.Text("Type", "Type"),
        F.Text("Category", "Category"), F.Text("Item", "Item"), F.Num("Quantity", "Qty"), F.Money("Gross", "Gross"),
        F.Money("Discount", "Discount"), F.Money("NetSales", "Net sales"), F.Money("Tax", "Tax"), F.Money("Total", "Total"),
        F.Money("Cost", "Cost"), F.Money("Profit", "Profit"), F.Pct("MarginPct", "Margin %"), F.Money("Commission", "Commission")
    };

    public async Task<IReadOnlyList<Row>> LoadAsync(IAppDbContext db, DateTime from, DateTime to, Guid? staff, CancellationToken ct)
    {
        var tickets = await db.Tickets.AsNoTracking().Include(t => t.Client).Include(t => t.Lines)
            .Where(t => t.Status == TicketStatus.Paid && t.ClosedAt >= from && t.ClosedAt < to && !t.IsDeleted).AsSplitQuery().ToListAsync(ct);
        var rows = new List<Row>();
        foreach (var t in tickets)
        foreach (var l in t.Lines.Where(l => staff == null || l.StaffId == staff))
        {
            var d = t.ClosedAt ?? t.OpenedAt;
            var profit = l.NetExTax - l.Cost;
            rows.Add(new Dictionary<string, object?>
            {
                ["Date"] = d.Date, ["Month"] = d.ToString("yyyy-MM"), ["Week"] = F.Week(d), ["Weekday"] = d.DayOfWeek.ToString(), ["Hour"] = d.Hour,
                ["Ticket"] = t.Number, ["Client"] = t.Client?.FullName ?? "Walk-in", ["Staff"] = string.IsNullOrEmpty(l.StaffName) ? "—" : l.StaffName,
                ["Type"] = F.LineType(l.Type), ["Category"] = l.Category, ["Item"] = l.Description, ["Quantity"] = l.Quantity,
                ["Gross"] = l.Gross, ["Discount"] = l.LineDiscount + l.AllocatedDiscount, ["NetSales"] = l.NetExTax, ["Tax"] = l.Tax,
                ["Total"] = l.LineTotal, ["Cost"] = l.Cost, ["Profit"] = profit,
                ["MarginPct"] = l.NetExTax == 0 ? 0m : Math.Round(profit / l.NetExTax * 100, 1), ["Commission"] = l.CommissionAmount
            });
        }
        return rows;
    }
}

public sealed class PaymentsDataSource : IReportDataSource
{
    public string Key => "payments";
    public string Name => "Payments";
    public string Description => "Every tender taken (cash, card, wallet, gift card...), including refunds.";
    public IReadOnlyList<ReportField> Fields { get; } = new[]
    {
        F.Date("Date", "Date"), F.Text("Month", "Month"), F.Int("Hour", "Hour"), F.Text("Method", "Method"),
        F.Money("Amount", "Amount"), F.Money("Change", "Change given"), F.Text("Ticket", "Ticket"), F.Text("Reference", "Reference"), F.Text("TakenBy", "Taken by")
    };

    public async Task<IReadOnlyList<Row>> LoadAsync(IAppDbContext db, DateTime from, DateTime to, Guid? staff, CancellationToken ct)
    {
        var payments = await db.Payments.AsNoTracking().Where(p => !p.IsVoided && p.PaidAt >= from && p.PaidAt < to).ToListAsync(ct);
        var ticketIds = payments.Select(p => p.TicketId).Distinct().ToList();
        var numbers = await db.Tickets.AsNoTracking().Where(t => ticketIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Number, ct);
        var names = await db.Staff.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.FirstName + " " + s.LastName, ct);
        return payments.Where(p => staff == null || p.TakenById == staff).Select(p => (Row)new Dictionary<string, object?>
        {
            ["Date"] = p.PaidAt.Date, ["Month"] = p.PaidAt.ToString("yyyy-MM"), ["Hour"] = p.PaidAt.Hour, ["Method"] = p.Method.ToString(),
            ["Amount"] = p.Amount, ["Change"] = p.Change, ["Ticket"] = numbers.GetValueOrDefault(p.TicketId, ""), ["Reference"] = p.Reference,
            ["TakenBy"] = names.GetValueOrDefault(p.TakenById, "")
        }).ToList();
    }
}

public sealed class AppointmentsDataSource : IReportDataSource
{
    public string Key => "appointments";
    public string Name => "Appointments";
    public string Description => "Booked services per stylist with status, source and timing (peak hours, no-shows, utilisation).";
    public IReadOnlyList<ReportField> Fields { get; } = new[]
    {
        F.Date("Date", "Date"), F.Text("Weekday", "Weekday"), F.Int("Hour", "Hour"), F.Text("Staff", "Staff"), F.Text("Client", "Client"),
        F.Text("Service", "Service"), F.Text("Status", "Status"), F.Text("Source", "Source"), F.Money("Value", "Value"),
        F.Int("Minutes", "Minutes"), new ReportField("Appointment", "Appointments", FieldType.Text, AggregateFunction.CountDistinct)
    };

    public async Task<IReadOnlyList<Row>> LoadAsync(IAppDbContext db, DateTime from, DateTime to, Guid? staff, CancellationToken ct)
    {
        var appts = await db.Appointments.AsNoTracking().Include(a => a.Client).Include(a => a.Items).ThenInclude(i => i.Service)
            .Include(a => a.Items).ThenInclude(i => i.Staff)
            .Where(a => !a.IsDeleted && a.Start >= from && a.Start < to).AsSplitQuery().ToListAsync(ct);
        return appts.SelectMany(a => a.Items.Where(i => staff == null || i.StaffId == staff).Select(i => (Row)new Dictionary<string, object?>
        {
            ["Date"] = i.Start.Date, ["Weekday"] = i.Start.DayOfWeek.ToString(), ["Hour"] = i.Start.Hour, ["Staff"] = i.Staff?.FullName ?? "",
            ["Client"] = a.ClientDisplayName, ["Service"] = i.Service?.Name ?? "", ["Status"] = a.Status.ToString(), ["Source"] = a.Source.ToString(),
            ["Value"] = i.Price, ["Minutes"] = i.DurationMinutes, ["Appointment"] = a.Id.ToString("N")[..8]
        })).ToList();
    }
}

public sealed class StaffEarningsDataSource : IReportDataSource
{
    public string Key => "earnings";
    public string Name => "Commission & tips";
    public string Description => "Commission entries and tip allocations per staff member.";
    public IReadOnlyList<ReportField> Fields { get; } = new[]
    {
        F.Date("Date", "Date"), F.Text("Month", "Month"), F.Text("Staff", "Staff"), F.Text("Type", "Type"), F.Text("Description", "Description"),
        F.Money("Basis", "Commissionable sales"), F.Money("Amount", "Amount"), F.Text("Paid", "Paid out")
    };

    public async Task<IReadOnlyList<Row>> LoadAsync(IAppDbContext db, DateTime from, DateTime to, Guid? staff, CancellationToken ct)
    {
        var names = await db.Staff.AsNoTracking().ToDictionaryAsync(s => s.Id, s => (s.FirstName + " " + s.LastName).Trim(), ct);
        var com = await db.CommissionEntries.AsNoTracking().Where(c => !c.IsDeleted && c.Date >= from && c.Date < to && (staff == null || c.StaffId == staff)).ToListAsync(ct);
        var tips = await db.TipAllocations.AsNoTracking().Where(t => !t.IsDeleted && t.Date >= from && t.Date < to && (staff == null || t.StaffId == staff)).ToListAsync(ct);
        var rows = com.Select(c => (Row)new Dictionary<string, object?>
        {
            ["Date"] = c.Date.Date, ["Month"] = c.Date.ToString("yyyy-MM"), ["Staff"] = names.GetValueOrDefault(c.StaffId, ""),
            ["Type"] = c.LineType == TicketLineType.Service ? "Service commission" : "Retail commission", ["Description"] = c.Description,
            ["Basis"] = c.Basis, ["Amount"] = c.Amount, ["Paid"] = c.PayoutId is null ? "No" : "Yes"
        }).ToList();
        rows.AddRange(tips.Select(t => (Row)new Dictionary<string, object?>
        {
            ["Date"] = t.Date.Date, ["Month"] = t.Date.ToString("yyyy-MM"),
            ["Staff"] = t.StaffId is { } sid ? names.GetValueOrDefault(sid, "") : "Tip pool",
            ["Type"] = "Tips", ["Description"] = "Tip", ["Basis"] = 0m, ["Amount"] = t.Amount, ["Paid"] = t.PayoutId is null ? "No" : "Yes"
        }));
        return rows;
    }
}

public sealed class StockMovementsDataSource : IReportDataSource
{
    public string Key => "stock";
    public string Name => "Stock movements";
    public string Description => "Receipts, sales, backbar usage, wastage and adjustments.";
    public IReadOnlyList<ReportField> Fields { get; } = new[]
    {
        F.Date("Date", "Date"), F.Text("Product", "Product"), F.Text("Brand", "Brand"), F.Text("Kind", "Kind"), F.Text("Movement", "Movement"),
        F.Num("Quantity", "Qty (base units)"), F.Text("Unit", "Unit"), F.Money("Value", "Value at cost"), F.Text("Reason", "Reason"), F.Text("Reference", "Reference")
    };

    public async Task<IReadOnlyList<Row>> LoadAsync(IAppDbContext db, DateTime from, DateTime to, Guid? staff, CancellationToken ct)
    {
        var moves = await db.StockMovements.AsNoTracking().Include(m => m.Product).Where(m => m.Date >= from && m.Date < to).ToListAsync(ct);
        return moves.Select(m => (Row)new Dictionary<string, object?>
        {
            ["Date"] = m.Date.Date, ["Product"] = m.Product?.Name ?? "", ["Brand"] = m.Product?.Brand ?? "", ["Kind"] = m.Product?.Kind.ToString() ?? "",
            ["Movement"] = m.Type.ToString(), ["Quantity"] = m.Quantity, ["Unit"] = m.Product?.BaseUnit ?? "", ["Value"] = m.Value,
            ["Reason"] = m.Reason, ["Reference"] = m.Reference
        }).ToList();
    }
}

public sealed class InventoryDataSource : IReportDataSource
{
    public string Key => "inventory";
    public string Name => "Inventory on hand";
    public string Description => "Current stock snapshot with valuation (date range is ignored).";
    public IReadOnlyList<ReportField> Fields { get; } = new[]
    {
        F.Text("Product", "Product"), F.Text("Brand", "Brand"), F.Text("Category", "Category"), F.Text("Kind", "Kind"),
        F.Num("OnHand", "On hand (base)"), F.Text("Unit", "Unit"), F.Num("Containers", "Containers"), F.Money("CostPrice", "Unit cost"),
        F.Money("StockValue", "Stock value"), F.Money("RetailValue", "Retail value"), F.Text("LowStock", "Low stock"), F.Text("Supplier", "Supplier")
    };

    public async Task<IReadOnlyList<Row>> LoadAsync(IAppDbContext db, DateTime from, DateTime to, Guid? staff, CancellationToken ct)
    {
        var products = await db.Products.AsNoTracking().Include(p => p.Supplier).Where(p => !p.IsDeleted && p.IsActive).ToListAsync(ct);
        return products.Select(p => (Row)new Dictionary<string, object?>
        {
            ["Product"] = p.Name, ["Brand"] = p.Brand, ["Category"] = p.Category, ["Kind"] = p.Kind.ToString(), ["OnHand"] = p.QuantityOnHand,
            ["Unit"] = p.BaseUnit, ["Containers"] = Math.Round(p.ContainersOnHand, 2), ["CostPrice"] = p.CostPrice, ["StockValue"] = p.StockValue,
            ["RetailValue"] = p.IsSellable ? Math.Round(p.ContainersOnHand * p.RetailPrice, 2) : 0m, ["LowStock"] = p.IsLowStock ? "Yes" : "No",
            ["Supplier"] = p.Supplier?.Name ?? ""
        }).ToList();
    }
}

public sealed class ClientsDataSource : IReportDataSource
{
    private readonly IClock _clock;
    public ClientsDataSource(IClock clock) => _clock = clock;

    public string Key => "clients";
    public string Name => "Clients & retention";
    public string Description => "Client list with visits, spend, recency and segment (Active / At risk / Lapsed / VIP).";
    public IReadOnlyList<ReportField> Fields { get; } = new[]
    {
        F.Text("Client", "Client"), F.Text("Segment", "Segment"), F.Int("Visits", "Visits"), F.Money("LifetimeSpend", "Lifetime spend"),
        F.Money("AverageSpend", "Avg spend"), F.Date("FirstVisit", "First visit"), F.Date("LastVisit", "Last visit"),
        F.Int("DaysSinceVisit", "Days since visit", AggregateFunction.Average), F.Text("PreferredStaff", "Preferred staff"),
        F.Int("LoyaltyPoints", "Points"), F.Int("NoShows", "No-shows"), F.Text("Source", "Referral source"), F.Text("NewInPeriod", "New in period")
    };

    public async Task<IReadOnlyList<Row>> LoadAsync(IAppDbContext db, DateTime from, DateTime to, Guid? staff, CancellationToken ct)
    {
        var clients = await db.Clients.AsNoTracking().Include(c => c.PreferredStaff).Where(c => !c.IsDeleted && (staff == null || c.PreferredStaffId == staff)).ToListAsync(ct);
        var today = _clock.Today;
        return clients.Select(c => (Row)new Dictionary<string, object?>
        {
            ["Client"] = c.FullName, ["Segment"] = ClientService.Segment(c, today), ["Visits"] = c.VisitCount, ["LifetimeSpend"] = c.LifetimeSpend,
            ["AverageSpend"] = c.VisitCount == 0 ? 0m : Math.Round(c.LifetimeSpend / c.VisitCount, 2), ["FirstVisit"] = c.FirstVisit?.Date,
            ["LastVisit"] = c.LastVisit?.Date, ["DaysSinceVisit"] = c.LastVisit is null ? (int?)null : (today - c.LastVisit.Value.Date).Days,
            ["PreferredStaff"] = c.PreferredStaff?.FullName ?? "", ["LoyaltyPoints"] = c.LoyaltyPoints, ["NoShows"] = c.NoShowCount,
            ["Source"] = c.ReferralSource, ["NewInPeriod"] = c.FirstVisit >= from && c.FirstVisit < to ? "Yes" : "No"
        }).ToList();
    }
}

public sealed class ExpensesDataSource : IReportDataSource
{
    public string Key => "expenses";
    public string Name => "Expenses";
    public string Description => "Business expenses by category and payment method.";
    public IReadOnlyList<ReportField> Fields { get; } = new[]
    {
        F.Date("Date", "Date"), F.Text("Month", "Month"), F.Text("Category", "Category"), F.Text("Description", "Description"),
        F.Money("Amount", "Amount"), F.Text("PaidWith", "Paid with")
    };

    public async Task<IReadOnlyList<Row>> LoadAsync(IAppDbContext db, DateTime from, DateTime to, Guid? staff, CancellationToken ct)
    {
        var list = await db.Expenses.AsNoTracking().Where(e => !e.IsDeleted && e.Date >= from && e.Date < to).ToListAsync(ct);
        return list.Select(e => (Row)new Dictionary<string, object?>
        {
            ["Date"] = e.Date.Date, ["Month"] = e.Date.ToString("yyyy-MM"), ["Category"] = e.Category, ["Description"] = e.Description,
            ["Amount"] = e.Amount, ["PaidWith"] = e.PaidWith.ToString()
        }).ToList();
    }
}
