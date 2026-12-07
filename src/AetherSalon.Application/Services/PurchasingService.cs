using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Calculations;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

/// <summary>Suppliers → Purchase Orders → Goods Received Notes → stock.</summary>
public class PurchasingService
{
    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IAuditLogger _audit;
    private readonly IClock _clock;
    private readonly InventoryService _inventory;

    public PurchasingService(IAppDbContextFactory factory, ISessionContext session, IAuditLogger audit, IClock clock, InventoryService inventory)
    {
        _factory = factory;
        _session = session;
        _audit = audit;
        _clock = clock;
        _inventory = inventory;
    }

    // ── Suppliers ──

    public async Task<List<Supplier>> GetSuppliersAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Suppliers.AsNoTracking().Where(s => !s.IsDeleted).OrderBy(s => s.Name).ToListAsync(ct);
    }

    public async Task<Supplier> SaveSupplierAsync(Supplier supplier, CancellationToken ct = default)
    {
        Demand(Permissions.Actions.Edit);
        if (string.IsNullOrWhiteSpace(supplier.Name)) throw new BusinessRuleException("Supplier name is required.");
        await using var db = _factory.Create();
        var existing = await db.Suppliers.FirstOrDefaultAsync(s => s.Id == supplier.Id, ct);
        if (existing is null) db.Suppliers.Add(supplier);
        else
        {
            existing.Name = supplier.Name;
            existing.ContactPerson = supplier.ContactPerson;
            existing.Phone = supplier.Phone;
            existing.Email = supplier.Email;
            existing.Address = supplier.Address;
            existing.AccountNumber = supplier.AccountNumber;
            existing.PaymentTerms = supplier.PaymentTerms;
            existing.LeadTimeDays = supplier.LeadTimeDays;
            existing.MinimumOrder = supplier.MinimumOrder;
            existing.Notes = supplier.Notes;
            existing.IsActive = supplier.IsActive;
        }
        await db.SaveChangesAsync(ct);
        return existing ?? supplier;
    }

    // ── Purchase orders ──

    public async Task<List<PurchaseOrder>> GetPurchaseOrdersAsync(PurchaseOrderStatus? status = null, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.PurchaseOrders.AsNoTracking().Include(p => p.Supplier).Include(p => p.Lines).ThenInclude(l => l.Product)
            .Where(p => !p.IsDeleted && (status == null || p.Status == status))
            .OrderByDescending(p => p.OrderDate).AsSplitQuery().ToListAsync(ct);
    }

    public async Task<PurchaseOrder> SavePurchaseOrderAsync(PurchaseOrder po, CancellationToken ct = default)
    {
        Demand(Permissions.Actions.Create);
        if (po.Lines.Count == 0) throw new BusinessRuleException("Add at least one product.");
        await using var db = _factory.Create();
        var existing = await db.PurchaseOrders.Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == po.Id, ct);
        if (existing is null)
        {
            po.Number = await NextNumberAsync(db, "PO", ct);
            po.BranchId = _session.BranchId;
            po.CreatedById = _session.CurrentStaff?.Id ?? Guid.Empty;
            po.Supplier = null;
            foreach (var l in po.Lines) { l.PurchaseOrderId = po.Id; l.Product = null; }
            db.PurchaseOrders.Add(po);
            _audit.Log(db, "PO.Created", nameof(PurchaseOrder), po.Id, po.Number);
        }
        else
        {
            if (existing.Status is not (PurchaseOrderStatus.Draft or PurchaseOrderStatus.Sent))
                throw new BusinessRuleException("Received orders can't be edited.");
            existing.SupplierId = po.SupplierId;
            existing.ExpectedDate = po.ExpectedDate;
            existing.Notes = po.Notes;
            db.PurchaseOrderLines.RemoveRange(existing.Lines);
            foreach (var l in po.Lines)
                db.PurchaseOrderLines.Add(new PurchaseOrderLine { PurchaseOrderId = existing.Id, ProductId = l.ProductId, QuantityOrdered = l.QuantityOrdered, UnitCost = l.UnitCost });
        }
        await db.SaveChangesAsync(ct);
        return existing ?? po;
    }

    /// <summary>Creates one draft PO per supplier from the reorder advisor's suggestions.</summary>
    public async Task<List<PurchaseOrder>> CreateFromSuggestionsAsync(IEnumerable<ReorderSuggestion> suggestions, CancellationToken ct = default)
    {
        var created = new List<PurchaseOrder>();
        foreach (var group in suggestions.Where(s => s.Product.SupplierId != null).GroupBy(s => s.Product.SupplierId!.Value))
        {
            var lead = group.First().Product.Supplier?.LeadTimeDays ?? 5;
            var po = new PurchaseOrder
            {
                SupplierId = group.Key, OrderDate = _clock.Today, ExpectedDate = _clock.Today.AddDays(lead),
                Notes = "Auto-generated from reorder suggestions"
            };
            foreach (var s in group)
                po.Lines.Add(new PurchaseOrderLine { ProductId = s.Product.Id, QuantityOrdered = s.SuggestedContainers, UnitCost = s.Product.CostPrice });
            created.Add(await SavePurchaseOrderAsync(po, ct));
        }
        return created;
    }

    public async Task SetPurchaseOrderStatusAsync(Guid poId, PurchaseOrderStatus status, CancellationToken ct = default)
    {
        Demand(Permissions.Actions.Edit);
        await using var db = _factory.Create();
        var po = await db.PurchaseOrders.FirstAsync(p => p.Id == poId, ct);
        if (po.Status == PurchaseOrderStatus.Received && status != PurchaseOrderStatus.Received)
            throw new BusinessRuleException("This order has already been fully received.");
        po.Status = status;
        _audit.Log(db, "PO.Status", nameof(PurchaseOrder), po.Id, $"{po.Number} → {status}");
        await db.SaveChangesAsync(ct);
    }

    // ── Goods received ──

    public async Task<List<GoodsReceivedNote>> GetGrnsAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.GoodsReceivedNotes.AsNoTracking().Include(g => g.Supplier).Include(g => g.PurchaseOrder)
            .Include(g => g.Lines).ThenInclude(l => l.Product)
            .Where(g => !g.IsDeleted).OrderByDescending(g => g.ReceivedDate).AsSplitQuery().ToListAsync(ct);
    }

    /// <summary>Pre-fills a GRN with everything still outstanding on a PO.</summary>
    public async Task<GoodsReceivedNote> DraftGrnFromPurchaseOrderAsync(Guid poId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var po = await db.PurchaseOrders.AsNoTracking().Include(p => p.Lines).ThenInclude(l => l.Product).Include(p => p.Supplier)
            .FirstAsync(p => p.Id == poId, ct);
        var grn = new GoodsReceivedNote
        {
            SupplierId = po.SupplierId, Supplier = po.Supplier, PurchaseOrderId = po.Id, PurchaseOrder = po,
            ReceivedDate = _clock.Today, ReceivedById = _session.CurrentStaff?.Id ?? Guid.Empty, BranchId = _session.BranchId
        };
        foreach (var l in po.Lines.Where(l => l.Outstanding > 0))
            grn.Lines.Add(new GrnLine
            {
                GoodsReceivedNoteId = grn.Id, ProductId = l.ProductId, Product = l.Product, PurchaseOrderLineId = l.Id,
                QuantityReceived = l.Outstanding, UnitCost = l.UnitCost
            });
        return grn;
    }

    /// <summary>
    /// Posts a GRN: stock goes up, weighted-average cost is updated, PO received quantities and status
    /// are updated. Posting is final; mistakes are corrected with a stock adjustment.
    /// </summary>
    public async Task<GoodsReceivedNote> PostGrnAsync(GoodsReceivedNote grn, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.PurchasingPostGrn)) throw new PermissionDeniedException(Permissions.PurchasingPostGrn);
        if (grn.Lines.Count == 0 || grn.Lines.All(l => l.QuantityReceived <= 0)) throw new BusinessRuleException("Nothing received on this note.");

        await using var db = _factory.Create();
        var now = _clock.Now;
        grn.Number = string.IsNullOrEmpty(grn.Number) ? await NextNumberAsync(db, "GRN", ct) : grn.Number;
        grn.Status = GrnStatus.Posted;
        grn.PostedAtUtc = _clock.UtcNow;
        grn.BranchId = _session.BranchId;
        grn.ReceivedById = _session.CurrentStaff?.Id ?? grn.ReceivedById;
        grn.Supplier = null;
        grn.PurchaseOrder = null;
        foreach (var l in grn.Lines) { l.GoodsReceivedNoteId = grn.Id; l.Product = null; }
        db.GoodsReceivedNotes.Add(grn);

        var productIds = grn.Lines.Select(l => l.ProductId).ToList();
        var products = await db.Products.Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

        // Freight is spread over the received lines by value so landed cost is accurate.
        var goodsValue = grn.Lines.Sum(l => l.LineTotal);
        foreach (var line in grn.Lines.Where(l => l.QuantityReceived > 0))
        {
            var p = products[line.ProductId];
            var freightShare = goodsValue > 0 ? grn.FreightCost * line.LineTotal / goodsValue : 0;
            var landedUnitCost = line.UnitCost + (line.QuantityReceived > 0 ? freightShare / line.QuantityReceived : 0);

            p.CostPrice = ReorderAdvisor.WeightedAverageCost(p.QuantityOnHand, p.CostPrice, p.ContainerSize, line.QuantityReceived, landedUnitCost);
            var baseQty = line.QuantityReceived * p.ContainerSize;
            p.QuantityOnHand += baseQty;
            if (p.SupplierId is null) p.SupplierId = grn.SupplierId;

            db.StockMovements.Add(new StockMovement
            {
                BranchId = grn.BranchId, ProductId = p.Id, Type = StockMovementType.Receipt, Quantity = baseQty,
                UnitCost = p.ContainerSize <= 0 ? landedUnitCost : landedUnitCost / p.ContainerSize, BalanceAfter = p.QuantityOnHand,
                Date = now, Reference = grn.Number, Reason = $"GRN {grn.Number} {grn.SupplierInvoiceNumber}".Trim(),
                GrnId = grn.Id, StaffId = _session.CurrentStaff?.Id
            });
        }

        if (grn.PurchaseOrderId is { } poId)
        {
            var po = await db.PurchaseOrders.Include(p => p.Lines).FirstAsync(p => p.Id == poId, ct);
            foreach (var line in grn.Lines)
            {
                var poLine = po.Lines.FirstOrDefault(l => l.Id == line.PurchaseOrderLineId) ?? po.Lines.FirstOrDefault(l => l.ProductId == line.ProductId);
                if (poLine is not null) poLine.QuantityReceived += line.QuantityReceived;
            }
            po.Status = po.Lines.All(l => l.Outstanding <= 0) ? PurchaseOrderStatus.Received : PurchaseOrderStatus.PartiallyReceived;
        }

        _audit.Log(db, "GRN.Posted", nameof(GoodsReceivedNote), grn.Id, $"{grn.Number} value {grn.Total:0.00}");
        await db.SaveChangesAsync(ct);
        return grn;
    }

    private static async Task<string> NextNumberAsync(IAppDbContext db, string prefix, CancellationToken ct)
    {
        var year = DateTime.Today.ToString("yy");
        int count = prefix == "PO" ? await db.PurchaseOrders.CountAsync(ct) : await db.GoodsReceivedNotes.CountAsync(ct);
        return $"{prefix}-{year}-{count + 1:0000}";
    }

    private void Demand(string action)
    {
        var p = Permissions.For(Permissions.Modules.Purchasing, action);
        if (!_session.Has(p)) throw new PermissionDeniedException(p);
    }
}
