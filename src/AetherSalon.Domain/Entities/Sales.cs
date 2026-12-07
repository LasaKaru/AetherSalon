using AetherSalon.Domain.Common;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Domain.Entities;

/// <summary>A sale ("ticket"). Usually opened from an appointment, but walk-up retail works too.</summary>
public class Ticket : BranchEntity
{
    public string Number { get; set; } = "";
    public Guid? ClientId { get; set; }
    public Client? Client { get; set; }
    public Guid? AppointmentId { get; set; }
    public Guid CashierId { get; set; }

    public TicketStatus Status { get; set; } = TicketStatus.Open;
    public DateTime OpenedAt { get; set; } = DateTime.Now;
    public DateTime? ClosedAt { get; set; }

    // Ticket-level discount (promo code or manual), allocated over discountable lines.
    public DiscountType? DiscountType { get; set; }
    public decimal DiscountValue { get; set; }
    public string DiscountReason { get; set; } = "";
    public Guid? PromotionId { get; set; }

    public decimal Subtotal { get; set; }
    public decimal DiscountTotal { get; set; }
    public decimal TaxTotal { get; set; }
    public decimal TipTotal { get; set; }
    public decimal Total { get; set; }
    public decimal PaidTotal { get; set; }
    public decimal Balance { get; set; }
    public bool PricesIncludeTax { get; set; }

    public int LoyaltyPointsEarned { get; set; }
    public int LoyaltyPointsRedeemed { get; set; }

    public string Notes { get; set; } = "";
    public string VoidReason { get; set; } = "";

    public List<TicketLine> Lines { get; set; } = new();
    public List<Payment> Payments { get; set; } = new();
    public List<TipAllocation> TipAllocations { get; set; } = new();
}

public class TicketLine : Entity
{
    public Guid TicketId { get; set; }
    public TicketLineType Type { get; set; }
    /// <summary>ServiceId, ProductId, PackageId, MembershipPlanId or GiftCardId depending on type.</summary>
    public Guid? ItemId { get; set; }
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    /// <summary>Extra identifier, e.g. the gift card code being sold.</summary>
    public string Reference { get; set; } = "";

    public Guid? StaffId { get; set; }
    public string StaffName { get; set; } = "";
    /// <summary>Optional assistant who shares the commission (e.g. a junior doing the blow-dry).</summary>
    public Guid? AssistantStaffId { get; set; }
    public decimal AssistantShare { get; set; }

    public decimal Quantity { get; set; } = 1;
    public decimal UnitPrice { get; set; }
    public decimal TaxRate { get; set; }

    public DiscountType? LineDiscountType { get; set; }
    public decimal LineDiscountValue { get; set; }
    public string DiscountReason { get; set; } = "";

    /// <summary>Set when the service is covered by a client package (prepaid).</summary>
    public Guid? ClientPackageItemId { get; set; }

    // Calculated fields
    public decimal Gross { get; set; }
    public decimal LineDiscount { get; set; }
    public decimal AllocatedDiscount { get; set; }
    public decimal NetExTax { get; set; }
    public decimal Tax { get; set; }
    public decimal LineTotal { get; set; }
    public decimal Cost { get; set; }
    public decimal CommissionAmount { get; set; }
    public int SortOrder { get; set; }

    /// <summary>Overrides the service's backbar recipe for this visit (e.g. from the colour formula).</summary>
    public List<TicketLineUsage> UsageOverrides { get; set; } = new();

    public bool IsDiscountable => Type is TicketLineType.Service or TicketLineType.Product && ClientPackageItemId is null;
}

public class TicketLineUsage : Entity
{
    public Guid TicketLineId { get; set; }
    public Guid ProductId { get; set; }
    public decimal Quantity { get; set; }
}

public class Payment : Entity
{
    public Guid TicketId { get; set; }
    public PaymentMethod Method { get; set; }
    public decimal Amount { get; set; }
    /// <summary>Cash handed over (may exceed amount; difference is change).</summary>
    public decimal Tendered { get; set; }
    public decimal Change { get; set; }
    /// <summary>Gift card code, card auth code, wallet transaction id...</summary>
    public string Reference { get; set; } = "";
    public DateTime PaidAt { get; set; } = DateTime.Now;
    public Guid TakenById { get; set; }
    public bool IsVoided { get; set; }
}
