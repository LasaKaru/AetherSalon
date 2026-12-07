using System.Text.Json;
using System.Text.Json.Serialization;
using AetherSalon.Application.Abstractions;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Reporting;

public sealed record ReportCatalogEntry(Guid? Id, string Name, string Category, string Description, bool IsBuiltIn, ReportDefinition Definition);

public class ReportService
{
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = false, Converters = { new JsonStringEnumConverter() } };

    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IClock _clock;
    private readonly Dictionary<string, IReportDataSource> _sources;

    public ReportService(IAppDbContextFactory factory, ISessionContext session, IClock clock, IEnumerable<IReportDataSource> sources)
    {
        _factory = factory;
        _session = session;
        _clock = clock;
        _sources = sources.ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<IReportDataSource> DataSources => _sources.Values.ToList();

    public IReportDataSource GetSource(string key) =>
        _sources.TryGetValue(key, out var s) ? s : throw new BusinessRuleException($"Unknown report data source '{key}'.");

    public async Task<List<ReportCatalogEntry>> GetCatalogAsync(CancellationToken ct = default)
    {
        var list = BuiltInReports.All.Select(d => new ReportCatalogEntry(null, d.Name, d.Category, d.Description, true, d)).ToList();
        await using var db = _factory.Create();
        var saved = await db.SavedReports.AsNoTracking().Where(r => !r.IsDeleted).OrderBy(r => r.Name).ToListAsync(ct);
        foreach (var r in saved)
        {
            var def = JsonSerializer.Deserialize<ReportDefinition>(r.DefinitionJson, Json) ?? new ReportDefinition();
            def.Name = r.Name;
            list.Add(new ReportCatalogEntry(r.Id, r.Name, r.Category, def.Description, false, def));
        }
        return list;
    }

    public async Task<ReportResult> RunAsync(ReportDefinition def, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.For(Permissions.Modules.Reports, Permissions.Actions.View)))
            throw new PermissionDeniedException("Reports.View");
        var source = GetSource(def.DataSource);
        var (from, to) = DatePresets.Resolve(def.DatePreset, _clock.Today, def.From, def.To);
        // Without "view all", stylists only ever see their own numbers.
        Guid? restrict = _session.Has(Permissions.ReportsViewAll) ? null : _session.CurrentStaff?.Id ?? Guid.Empty;
        await using var db = _factory.Create();
        var rows = await source.LoadAsync(db, from, to, restrict, ct);
        return ReportEngine.Run(def, source.Fields, rows, from, to);
    }

    public async Task<Guid> SaveAsync(Guid? id, ReportDefinition def, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var json = JsonSerializer.Serialize(def, Json);
        var existing = id is null ? null : await db.SavedReports.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (existing is null)
        {
            existing = new SavedReport { Name = def.Name, Category = def.Category, DefinitionJson = json, OwnerStaffId = _session.CurrentStaff?.Id };
            db.SavedReports.Add(existing);
        }
        else
        {
            existing.Name = def.Name;
            existing.Category = def.Category;
            existing.DefinitionJson = json;
        }
        await db.SaveChangesAsync(ct);
        return existing.Id;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var r = await db.SavedReports.FirstAsync(x => x.Id == id, ct);
        r.IsDeleted = true;
        await db.SaveChangesAsync(ct);
    }

    public static ReportDefinition Clone(ReportDefinition def) =>
        JsonSerializer.Deserialize<ReportDefinition>(JsonSerializer.Serialize(def, Json), Json)!;
}

/// <summary>The out-of-the-box report pack. Every one can be opened in the builder and customised.</summary>
public static class BuiltInReports
{
    private static ReportColumn C(string field, AggregateFunction agg = AggregateFunction.None, string? label = null) => new() { Field = field, Aggregate = agg, Label = label };
    private static ReportFilter Filter(string field, FilterOperator op, string value) => new() { Field = field, Operator = op, Value = value };

    public static IReadOnlyList<ReportDefinition> All { get; } = new List<ReportDefinition>
    {
        new() { Name = "Daily sales", Category = "Sales", Description = "Net sales, tax and tickets per day.", DataSource = "sales",
            GroupBy = { "Date" }, Columns = { C("Date"), C("Ticket", AggregateFunction.CountDistinct, "Tickets"), C("NetSales"), C("Tax"), C("Total"), C("Discount") }, Chart = "Line" },
        new() { Name = "Sales by staff", Category = "Sales", Description = "Service and retail revenue per team member.", DataSource = "sales",
            GroupBy = { "Staff", "Type" }, Columns = { C("Staff"), C("Type"), C("Quantity"), C("NetSales"), C("Commission") } },
        new() { Name = "Sales by service", Category = "Sales", Description = "Which services earn the most, with backbar cost and profit.", DataSource = "sales",
            Filters = { Filter("Type", FilterOperator.Equals, "Service") }, GroupBy = { "Item" },
            Columns = { C("Item"), C("Quantity"), C("NetSales"), C("Cost"), C("Profit"), C("MarginPct") } },
        new() { Name = "Sales by category", Category = "Sales", Description = "Revenue split by service category and product brand.", DataSource = "sales",
            GroupBy = { "Type", "Category" }, Columns = { C("Type"), C("Category"), C("Quantity"), C("NetSales") } },
        new() { Name = "Retail product sales", Category = "Sales", Description = "Best-selling retail products.", DataSource = "sales",
            Filters = { Filter("Type", FilterOperator.Equals, "Retail") }, GroupBy = { "Item" }, Columns = { C("Item"), C("Quantity"), C("NetSales"), C("Profit") }, Top = 25 },
        new() { Name = "Payment methods", Category = "Sales", Description = "Takings by tender type.", DataSource = "payments",
            GroupBy = { "Method" }, Columns = { C("Method"), C("Ticket", AggregateFunction.CountDistinct, "Tickets"), C("Amount") } },
        new() { Name = "Profitability: service vs retail", Category = "Sales", Description = "True profit after product cost.", DataSource = "sales",
            GroupBy = { "Type" }, Columns = { C("Type"), C("NetSales"), C("Cost"), C("Profit"), C("MarginPct") } },
        new() { Name = "Commission & tips by staff", Category = "Staff", Description = "What each team member has earned.", DataSource = "earnings",
            GroupBy = { "Staff", "Type" }, Columns = { C("Staff"), C("Type"), C("Basis"), C("Amount") } },
        new() { Name = "Peak hours", Category = "Appointments", Description = "When the salon is busiest.", DataSource = "appointments",
            Filters = { Filter("Status", FilterOperator.NotEquals, "Cancelled") }, GroupBy = { "Hour" },
            Columns = { C("Hour"), C("Appointment", AggregateFunction.CountDistinct, "Appointments"), C("Minutes"), C("Value") } },
        new() { Name = "Busiest weekdays", Category = "Appointments", Description = "Bookings per day of the week.", DataSource = "appointments",
            Filters = { Filter("Status", FilterOperator.NotEquals, "Cancelled") }, GroupBy = { "Weekday" },
            Columns = { C("Weekday"), C("Appointment", AggregateFunction.CountDistinct, "Appointments"), C("Value") } },
        new() { Name = "No-shows & cancellations", Category = "Appointments", Description = "Lost bookings by staff.", DataSource = "appointments",
            Filters = { Filter("Status", FilterOperator.In, "NoShow,Cancelled") }, GroupBy = { "Staff", "Status" },
            Columns = { C("Staff"), C("Status"), C("Appointment", AggregateFunction.CountDistinct, "Count"), C("Value", label: "Lost value") } },
        new() { Name = "Booking sources", Category = "Appointments", Description = "Phone vs walk-in vs online.", DataSource = "appointments",
            GroupBy = { "Source" }, Columns = { C("Source"), C("Appointment", AggregateFunction.CountDistinct, "Appointments"), C("Value") } },
        new() { Name = "Client retention", Category = "Clients", Description = "Active, at-risk and lapsed clients.", DataSource = "clients",
            GroupBy = { "Segment" }, Columns = { C("Segment"), C("Client", AggregateFunction.Count, "Clients"), C("LifetimeSpend"), C("DaysSinceVisit", AggregateFunction.Average) } },
        new() { Name = "Top clients", Category = "Clients", Description = "Highest lifetime value.", DataSource = "clients",
            Columns = { C("Client"), C("Segment"), C("Visits"), C("LifetimeSpend"), C("LastVisit"), C("PreferredStaff") }, SortBy = "LifetimeSpend", Top = 25, Chart = "None" },
        new() { Name = "New clients", Category = "Clients", Description = "First visits in the period by referral source.", DataSource = "clients",
            Filters = { Filter("NewInPeriod", FilterOperator.Equals, "Yes") }, GroupBy = { "Source" }, Columns = { C("Source"), C("Client", AggregateFunction.Count, "New clients"), C("LifetimeSpend") } },
        new() { Name = "Inventory valuation", Category = "Inventory", Description = "Stock value at cost and retail.", DataSource = "inventory",
            GroupBy = { "Kind", "Brand" }, Columns = { C("Kind"), C("Brand"), C("Product", AggregateFunction.Count, "SKUs"), C("StockValue"), C("RetailValue") } },
        new() { Name = "Low stock", Category = "Inventory", Description = "Items at or below their reorder level.", DataSource = "inventory",
            Filters = { Filter("LowStock", FilterOperator.Equals, "Yes") }, Columns = { C("Product"), C("Brand"), C("Kind"), C("Containers"), C("Supplier") }, Chart = "None" },
        new() { Name = "Stock movement summary", Category = "Inventory", Description = "Usage, sales, receipts and wastage.", DataSource = "stock",
            GroupBy = { "Movement" }, Columns = { C("Movement"), C("Product", AggregateFunction.CountDistinct, "Products"), C("Value") } },
        new() { Name = "Backbar usage by product", Category = "Inventory", Description = "What services consume.", DataSource = "stock",
            Filters = { Filter("Movement", FilterOperator.Equals, "ServiceUsage") }, GroupBy = { "Product", "Unit" }, Columns = { C("Product"), C("Unit"), C("Quantity"), C("Value") } },
        new() { Name = "Expenses by category", Category = "Finance", Description = "Where the money goes.", DataSource = "expenses",
            GroupBy = { "Category" }, Columns = { C("Category"), C("Amount") } },
    };
}
