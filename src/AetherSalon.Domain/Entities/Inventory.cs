using AetherSalon.Domain.Common;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Domain.Entities;

/// <summary>
/// A stock item. Quantities are always tracked in the <see cref="BaseUnit"/> (ml, g or pcs) so a
/// 1000 ml colour tube can be partially consumed by services and still be bought/sold as one unit.
/// </summary>
public class Product : Entity
{
    public string Sku { get; set; } = "";
    public string Barcode { get; set; } = "";
    public string Name { get; set; } = "";
    public string Brand { get; set; } = "";
    public string Category { get; set; } = "";
    public ProductKind Kind { get; set; } = ProductKind.Retail;

    /// <summary>"pcs", "ml" or "g".</summary>
    public string BaseUnit { get; set; } = "pcs";
    /// <summary>Base units in one sellable/purchasable container (1 for retail items in pcs).</summary>
    public decimal ContainerSize { get; set; } = 1;

    /// <summary>Weighted average cost of one container.</summary>
    public decimal CostPrice { get; set; }
    public decimal RetailPrice { get; set; }
    public decimal TaxRate { get; set; }

    /// <summary>On-hand quantity in base units.</summary>
    public decimal QuantityOnHand { get; set; }
    /// <summary>Reorder when on-hand (base units) falls to or below this.</summary>
    public decimal ReorderLevel { get; set; }
    /// <summary>Containers to order when restocking (0 = let the advisor decide).</summary>
    public decimal ReorderQuantity { get; set; }

    public Guid? SupplierId { get; set; }
    public Supplier? Supplier { get; set; }
    public bool IsActive { get; set; } = true;
    public string? ImagePath { get; set; }

    public decimal CostPerBaseUnit => ContainerSize <= 0 ? CostPrice : CostPrice / ContainerSize;
    public decimal ContainersOnHand => ContainerSize <= 0 ? QuantityOnHand : QuantityOnHand / ContainerSize;
    public decimal StockValue => Money.Round(QuantityOnHand * CostPerBaseUnit);
    public bool IsLowStock => QuantityOnHand <= ReorderLevel;
    public bool IsSellable => Kind is ProductKind.Retail or ProductKind.Both;
    public bool IsBackbar => Kind is ProductKind.Backbar or ProductKind.Both;
}

public class StockMovement : BranchEntity
{
    public Guid ProductId { get; set; }
    public Product? Product { get; set; }
    public StockMovementType Type { get; set; }
    /// <summary>Signed quantity in base units (+ in, − out).</summary>
    public decimal Quantity { get; set; }
    public decimal UnitCost { get; set; }
    public decimal BalanceAfter { get; set; }
    public DateTime Date { get; set; } = DateTime.Now;
    public string Reference { get; set; } = "";
    public string Reason { get; set; } = "";
    public Guid? StaffId { get; set; }
    public Guid? TicketId { get; set; }
    public Guid? GrnId { get; set; }

    public decimal Value => Money.Round(Quantity * UnitCost);
}

public class Supplier : Entity
{
    public string Name { get; set; } = "";
    public string ContactPerson { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Email { get; set; } = "";
    public string Address { get; set; } = "";
    public string AccountNumber { get; set; } = "";
    public string PaymentTerms { get; set; } = "30 days";
    public int LeadTimeDays { get; set; } = 5;
    public decimal MinimumOrder { get; set; }
    public string Notes { get; set; } = "";
    public bool IsActive { get; set; } = true;
}

public class PurchaseOrder : BranchEntity
{
    public string Number { get; set; } = "";
    public Guid SupplierId { get; set; }
    public Supplier? Supplier { get; set; }
    public PurchaseOrderStatus Status { get; set; } = PurchaseOrderStatus.Draft;
    public DateTime OrderDate { get; set; } = DateTime.Today;
    public DateTime? ExpectedDate { get; set; }
    public string Notes { get; set; } = "";
    public Guid CreatedById { get; set; }
    public List<PurchaseOrderLine> Lines { get; set; } = new();

    public decimal Total => Lines.Sum(l => l.LineTotal);
}

public class PurchaseOrderLine : Entity
{
    public Guid PurchaseOrderId { get; set; }
    public Guid ProductId { get; set; }
    public Product? Product { get; set; }
    /// <summary>Containers ordered.</summary>
    public decimal QuantityOrdered { get; set; }
    public decimal QuantityReceived { get; set; }
    public decimal UnitCost { get; set; }

    public decimal LineTotal => Money.Round(QuantityOrdered * UnitCost);
    public decimal Outstanding => Math.Max(0, QuantityOrdered - QuantityReceived);
}

/// <summary>Goods Received Note: records what actually arrived (may differ from the PO).</summary>
public class GoodsReceivedNote : BranchEntity
{
    public string Number { get; set; } = "";
    public Guid SupplierId { get; set; }
    public Supplier? Supplier { get; set; }
    public Guid? PurchaseOrderId { get; set; }
    public PurchaseOrder? PurchaseOrder { get; set; }
    public GrnStatus Status { get; set; } = GrnStatus.Draft;
    public DateTime ReceivedDate { get; set; } = DateTime.Today;
    public string SupplierInvoiceNumber { get; set; } = "";
    public decimal FreightCost { get; set; }
    public string Notes { get; set; } = "";
    public Guid ReceivedById { get; set; }
    public DateTime? PostedAtUtc { get; set; }
    public List<GrnLine> Lines { get; set; } = new();

    public decimal Total => Lines.Sum(l => l.LineTotal) + FreightCost;
}

public class GrnLine : Entity
{
    public Guid GoodsReceivedNoteId { get; set; }
    public Guid ProductId { get; set; }
    public Product? Product { get; set; }
    public Guid? PurchaseOrderLineId { get; set; }
    /// <summary>Containers received in good condition.</summary>
    public decimal QuantityReceived { get; set; }
    public decimal QuantityDamaged { get; set; }
    public decimal UnitCost { get; set; }
    public string BatchNumber { get; set; } = "";
    public DateTime? ExpiryDate { get; set; }

    public decimal LineTotal => Money.Round(QuantityReceived * UnitCost);
}
