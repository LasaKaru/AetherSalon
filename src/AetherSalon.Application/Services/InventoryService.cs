using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Calculations;
using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

public sealed record InventoryValuation(decimal RetailCostValue, decimal RetailSellValue, decimal BackbarCostValue, int LowStockCount, int SkuCount);

public sealed record StockCountLine(Guid ProductId, decimal CountedContainers);

public class InventoryService
{
    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IAuditLogger _audit;
    private readonly IClock _clock;

    public InventoryService(IAppDbContextFactory factory, ISessionContext session, IAuditLogger audit, IClock clock)
    {
        _factory = factory;
        _session = session;
        _audit = audit;
        _clock = clock;
    }

    public async Task<List<Product>> GetProductsAsync(ProductKind? kind = null, string? search = null, bool includeInactive = false, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var q = db.Products.AsNoTracking().Include(p => p.Supplier).Where(p => !p.IsDeleted && (includeInactive || p.IsActive));
        if (kind == ProductKind.Retail) q = q.Where(p => p.Kind == ProductKind.Retail || p.Kind == ProductKind.Both);
        else if (kind == ProductKind.Backbar) q = q.Where(p => p.Kind == ProductKind.Backbar || p.Kind == ProductKind.Both);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(p => p.Name.ToLower().Contains(s) || p.Brand.ToLower().Contains(s) || p.Sku.ToLower().Contains(s) || p.Barcode == search.Trim());
        }
        return await q.OrderBy(p => p.Brand).ThenBy(p => p.Name).ToListAsync(ct);
    }

    public async Task<Product?> FindByBarcodeAsync(string code, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var c = code.Trim();
        return await db.Products.AsNoTracking().FirstOrDefaultAsync(p => !p.IsDeleted && (p.Barcode == c || p.Sku == c), ct);
    }

    public async Task<Product> SaveProductAsync(Product product, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(product.Name)) throw new BusinessRuleException("Product name is required.");
        if (product.ContainerSize <= 0) throw new BusinessRuleException("Container size must be greater than zero.");
        await using var db = _factory.Create();
        var existing = await db.Products.FirstOrDefaultAsync(p => p.Id == product.Id, ct);
        Demand(existing is null ? Permissions.Actions.Create : Permissions.Actions.Edit);
        if (!string.IsNullOrWhiteSpace(product.Sku) && await db.Products.AnyAsync(p => p.Id != product.Id && p.Sku == product.Sku && !p.IsDeleted, ct))
            throw new BusinessRuleException($"SKU {product.Sku} is already used.");

        if (existing is null)
        {
            var opening = product.QuantityOnHand;
            product.Supplier = null;
            db.Products.Add(product);
            if (opening != 0)
                db.StockMovements.Add(new StockMovement
                {
                    BranchId = _session.BranchId, ProductId = product.Id, Type = StockMovementType.StockTake, Quantity = opening,
                    UnitCost = product.CostPerBaseUnit, BalanceAfter = opening, Date = _clock.Now, Reason = "Opening stock", StaffId = _session.CurrentStaff?.Id
                });
        }
        else
        {
            existing.Sku = product.Sku;
            existing.Barcode = product.Barcode;
            existing.Name = product.Name;
            existing.Brand = product.Brand;
            existing.Category = product.Category;
            existing.Kind = product.Kind;
            existing.BaseUnit = product.BaseUnit;
            existing.ContainerSize = product.ContainerSize;
            existing.CostPrice = product.CostPrice;
            existing.RetailPrice = product.RetailPrice;
            existing.TaxRate = product.TaxRate;
            existing.ReorderLevel = product.ReorderLevel;
            existing.ReorderQuantity = product.ReorderQuantity;
            existing.SupplierId = product.SupplierId;
            existing.IsActive = product.IsActive;
            existing.ImagePath = product.ImagePath;
        }
        _audit.Log(db, "Product.Saved", nameof(Product), product.Id, product.Name);
        await db.SaveChangesAsync(ct);
        return existing ?? product;
    }

    /// <summary>Manual adjustment: positive/negative quantity in base units (wastage, breakage, found stock...).</summary>
    public async Task<StockMovement> AdjustAsync(Guid productId, decimal quantityBase, StockMovementType type, string reason, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.InventoryAdjust)) throw new PermissionDeniedException(Permissions.InventoryAdjust);
        if (string.IsNullOrWhiteSpace(reason)) throw new BusinessRuleException("A reason is required for stock adjustments.");
        if (type is StockMovementType.Wastage && quantityBase > 0) quantityBase = -quantityBase;
        await using var db = _factory.Create();
        var p = await db.Products.FirstAsync(x => x.Id == productId, ct);
        var move = Apply(db, p, type, quantityBase, reason, "ADJ");
        _audit.Log(db, "Stock.Adjusted", nameof(Product), p.Id, $"{type} {quantityBase:+0.##;-0.##} {p.BaseUnit}: {reason}");
        await db.SaveChangesAsync(ct);
        return move;
    }

    /// <summary>Stock-take: sets on-hand to the counted quantity and records the variance.</summary>
    public async Task<decimal> PostStockTakeAsync(IEnumerable<StockCountLine> counts, string reference, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.InventoryAdjust)) throw new PermissionDeniedException(Permissions.InventoryAdjust);
        await using var db = _factory.Create();
        decimal varianceValue = 0;
        foreach (var c in counts)
        {
            var p = await db.Products.FirstAsync(x => x.Id == c.ProductId, ct);
            var counted = c.CountedContainers * p.ContainerSize;
            var diff = counted - p.QuantityOnHand;
            if (diff == 0) continue;
            varianceValue += Money.Round(diff * p.CostPerBaseUnit);
            Apply(db, p, StockMovementType.StockTake, diff, "Stock take", reference);
        }
        _audit.Log(db, "Stock.Take", nameof(Product), null, $"{reference}: variance {varianceValue:0.00}");
        await db.SaveChangesAsync(ct);
        return varianceValue;
    }

    public async Task<List<StockMovement>> GetMovementsAsync(Guid? productId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.StockMovements.AsNoTracking().Include(m => m.Product)
            .Where(m => (productId == null || m.ProductId == productId) && m.Date >= from && m.Date < to)
            .OrderByDescending(m => m.Date).Take(2000).ToListAsync(ct);
    }

    public async Task<List<ReorderSuggestion>> GetReorderSuggestionsAsync(int lookbackDays = 30, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var since = _clock.Today.AddDays(-lookbackDays);
        var products = await db.Products.AsNoTracking().Include(p => p.Supplier).Where(p => !p.IsDeleted && p.IsActive).ToListAsync(ct);
        var usage = (await db.StockMovements.AsNoTracking()
                .Where(m => m.Date >= since && (m.Type == StockMovementType.Sale || m.Type == StockMovementType.ServiceUsage))
                .Select(m => new { m.ProductId, m.Quantity }).ToListAsync(ct))
            .GroupBy(m => m.ProductId).ToDictionary(g => g.Key, g => -g.Sum(x => x.Quantity));

        return products
            .Select(p => ReorderAdvisor.Evaluate(p, usage.GetValueOrDefault(p.Id), lookbackDays, p.Supplier?.LeadTimeDays ?? 5))
            .Where(s => s is not null).Select(s => s!)
            .OrderBy(s => s.DaysOfStockLeft ?? int.MaxValue).ToList();
    }

    public async Task<InventoryValuation> GetValuationAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var products = await db.Products.AsNoTracking().Where(p => !p.IsDeleted && p.IsActive).ToListAsync(ct);
        var retail = products.Where(p => p.IsSellable).ToList();
        var backbar = products.Where(p => p.Kind == ProductKind.Backbar).ToList();
        return new InventoryValuation(
            retail.Sum(p => p.StockValue),
            Money.Round(retail.Sum(p => p.ContainersOnHand * p.RetailPrice)),
            backbar.Sum(p => p.StockValue),
            products.Count(p => p.IsLowStock),
            products.Count);
    }

    private StockMovement Apply(IAppDbContext db, Product p, StockMovementType type, decimal qty, string reason, string reference)
    {
        p.QuantityOnHand += qty;
        var m = new StockMovement
        {
            BranchId = _session.BranchId, ProductId = p.Id, Type = type, Quantity = qty, UnitCost = p.CostPerBaseUnit,
            BalanceAfter = p.QuantityOnHand, Date = _clock.Now, Reason = reason, Reference = reference, StaffId = _session.CurrentStaff?.Id
        };
        db.StockMovements.Add(m);
        return m;
    }

    private void Demand(string action)
    {
        var p = Permissions.For(Permissions.Modules.Inventory, action);
        if (!_session.Has(p)) throw new PermissionDeniedException(p);
    }
}
