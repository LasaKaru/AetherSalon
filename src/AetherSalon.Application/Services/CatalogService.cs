using AetherSalon.Application.Abstractions;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

public sealed record ServiceProfitability(Service Service, decimal BackbarCost, decimal Margin, decimal MarginPercent);

public class CatalogService
{
    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IAuditLogger _audit;

    public CatalogService(IAppDbContextFactory factory, ISessionContext session, IAuditLogger audit)
    {
        _factory = factory;
        _session = session;
        _audit = audit;
    }

    public async Task<List<ServiceCategory>> GetCategoriesAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.ServiceCategories.AsNoTracking().Where(c => !c.IsDeleted).OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ToListAsync(ct);
    }

    public async Task<List<Service>> GetServicesAsync(bool includeInactive = false, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Services.AsNoTracking().Include(s => s.Category).Include(s => s.ProductUsages).ThenInclude(u => u.Product)
            .Where(s => !s.IsDeleted && (includeInactive || s.IsActive))
            .OrderBy(s => s.Category!.SortOrder).ThenBy(s => s.SortOrder).ThenBy(s => s.Name)
            .AsSplitQuery().ToListAsync(ct);
    }

    /// <summary>True profitability: price minus backbar product cost per service.</summary>
    public async Task<List<ServiceProfitability>> GetProfitabilityAsync(CancellationToken ct = default)
    {
        var services = await GetServicesAsync(false, ct);
        return services.Select(s =>
        {
            var cost = Math.Round(s.ProductUsages.Sum(u => u.Quantity * (u.Product?.CostPerBaseUnit ?? 0)), 2);
            var margin = s.Price - cost;
            return new ServiceProfitability(s, cost, margin, s.Price == 0 ? 0 : Math.Round(margin / s.Price * 100, 1));
        }).ToList();
    }

    public async Task SaveCategoryAsync(ServiceCategory category, CancellationToken ct = default)
    {
        Demand(Permissions.Actions.Edit);
        await using var db = _factory.Create();
        var existing = await db.ServiceCategories.FirstOrDefaultAsync(c => c.Id == category.Id, ct);
        if (existing is null) db.ServiceCategories.Add(category);
        else
        {
            existing.Name = category.Name;
            existing.Color = category.Color;
            existing.Icon = category.Icon;
            existing.SortOrder = category.SortOrder;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<Service> SaveServiceAsync(Service service, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(service.Name)) throw new BusinessRuleException("Service name is required.");
        if (service.ProcessingOffsetMinutes + service.ProcessingMinutes > service.DurationMinutes)
            throw new BusinessRuleException("Processing time must fit inside the service duration.");
        await using var db = _factory.Create();
        var existing = await db.Services.Include(s => s.ProductUsages).FirstOrDefaultAsync(s => s.Id == service.Id, ct);
        Demand(existing is null ? Permissions.Actions.Create : Permissions.Actions.Edit);
        if (existing is null)
        {
            service.Category = null;
            foreach (var u in service.ProductUsages) { u.ServiceId = service.Id; u.Product = null; }
            db.Services.Add(service);
        }
        else
        {
            existing.Name = service.Name;
            existing.Code = service.Code;
            existing.Description = service.Description;
            existing.CategoryId = service.CategoryId;
            existing.Price = service.Price;
            existing.TaxRate = service.TaxRate;
            existing.DurationMinutes = service.DurationMinutes;
            existing.ProcessingOffsetMinutes = service.ProcessingOffsetMinutes;
            existing.ProcessingMinutes = service.ProcessingMinutes;
            existing.BufferMinutes = service.BufferMinutes;
            existing.RebookIntervalDays = service.RebookIntervalDays;
            existing.IsAddOn = service.IsAddOn;
            existing.IsOnlineBookable = service.IsOnlineBookable;
            existing.RequiresDeposit = service.RequiresDeposit;
            existing.DepositAmount = service.DepositAmount;
            existing.IsActive = service.IsActive;
            existing.SortOrder = service.SortOrder;
            existing.Color = service.Color;
            db.ServiceProductUsages.RemoveRange(existing.ProductUsages);
            foreach (var u in service.ProductUsages)
                db.ServiceProductUsages.Add(new ServiceProductUsage { ServiceId = existing.Id, ProductId = u.ProductId, Quantity = u.Quantity });
        }
        _audit.Log(db, "Service.Saved", nameof(Service), service.Id, $"{service.Name} {service.Price:0.00}");
        await db.SaveChangesAsync(ct);
        return existing ?? service;
    }

    public async Task DeleteServiceAsync(Guid serviceId, CancellationToken ct = default)
    {
        Demand(Permissions.Actions.Delete);
        await using var db = _factory.Create();
        var s = await db.Services.FirstAsync(x => x.Id == serviceId, ct);
        s.IsDeleted = true;
        s.IsActive = false;
        await db.SaveChangesAsync(ct);
    }

    private void Demand(string action)
    {
        var p = Permissions.For(Permissions.Modules.Services, action);
        if (!_session.Has(p)) throw new PermissionDeniedException(p);
    }
}
