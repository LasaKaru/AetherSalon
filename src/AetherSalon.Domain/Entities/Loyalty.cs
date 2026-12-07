using AetherSalon.Domain.Common;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Domain.Entities;

/// <summary>A prepaid bundle, e.g. "5 Blow-dries" or "Bridal package".</summary>
public class Package : Entity
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public decimal Price { get; set; }
    public int ValidityDays { get; set; } = 365;
    public bool IsActive { get; set; } = true;
    public List<PackageItem> Items { get; set; } = new();
}

public class PackageItem : Entity
{
    public Guid PackageId { get; set; }
    public Guid ServiceId { get; set; }
    public Service? Service { get; set; }
    public int Quantity { get; set; }
}

public class ClientPackage : Entity
{
    public Guid ClientId { get; set; }
    public Guid PackageId { get; set; }
    public Package? Package { get; set; }
    public string Name { get; set; } = "";
    public DateTime PurchasedOn { get; set; } = DateTime.Today;
    public DateTime ExpiresOn { get; set; }
    public decimal PricePaid { get; set; }
    public Guid? TicketId { get; set; }
    public List<ClientPackageItem> Items { get; set; } = new();

    public bool IsExpired(DateTime today) => today.Date > ExpiresOn.Date;
    public int RemainingSessions => Items.Sum(i => i.Remaining);
}

public class ClientPackageItem : Entity
{
    public Guid ClientPackageId { get; set; }
    public Guid ServiceId { get; set; }
    public string ServiceName { get; set; } = "";
    public int QuantityTotal { get; set; }
    public int QuantityUsed { get; set; }
    public int Remaining => QuantityTotal - QuantityUsed;
}

public class MembershipPlan : Entity
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public decimal Fee { get; set; }
    public int BillingIntervalMonths { get; set; } = 1;
    public decimal ServiceDiscountPercent { get; set; }
    public decimal RetailDiscountPercent { get; set; }
    /// <summary>Optional included service credit each billing period (e.g. one blow-dry a month).</summary>
    public Guid? IncludedServiceId { get; set; }
    public int IncludedQuantityPerPeriod { get; set; }
    public decimal LoyaltyMultiplier { get; set; } = 1m;
    public string Color { get; set; } = "#C9A24A";
    public bool IsActive { get; set; } = true;
}

public class ClientMembership : Entity
{
    public Guid ClientId { get; set; }
    public Guid MembershipPlanId { get; set; }
    public MembershipPlan? Plan { get; set; }
    public MembershipStatus Status { get; set; } = MembershipStatus.Active;
    public DateTime StartDate { get; set; } = DateTime.Today;
    public DateTime NextBillingDate { get; set; }
    public DateTime? EndDate { get; set; }
    public int CreditsRemaining { get; set; }

    public bool IsActiveOn(DateTime date) =>
        Status == MembershipStatus.Active && date.Date >= StartDate.Date && (EndDate is null || date.Date <= EndDate.Value.Date);
}

public class GiftCard : Entity
{
    public string Code { get; set; } = "";
    public decimal InitialValue { get; set; }
    public decimal Balance { get; set; }
    public DateTime IssuedOn { get; set; } = DateTime.Today;
    public DateTime? ExpiresOn { get; set; }
    public Guid? PurchaserClientId { get; set; }
    public string RecipientName { get; set; } = "";
    public string Message { get; set; } = "";
    public GiftCardStatus Status { get; set; } = GiftCardStatus.Active;
    public List<GiftCardTransaction> Transactions { get; set; } = new();

    public bool IsUsable(DateTime today) =>
        Status == GiftCardStatus.Active && Balance > 0 && (ExpiresOn is null || today.Date <= ExpiresOn.Value.Date);
}

public class GiftCardTransaction : Entity
{
    public Guid GiftCardId { get; set; }
    public DateTime Date { get; set; } = DateTime.Now;
    /// <summary>Positive = load, negative = redemption.</summary>
    public decimal Amount { get; set; }
    public decimal BalanceAfter { get; set; }
    public Guid? TicketId { get; set; }
    public string Note { get; set; } = "";
}

public class LoyaltyTransaction : Entity
{
    public Guid ClientId { get; set; }
    public DateTime Date { get; set; } = DateTime.Now;
    public LoyaltyTransactionType Type { get; set; }
    public int Points { get; set; }
    public int BalanceAfter { get; set; }
    public Guid? TicketId { get; set; }
    public string Note { get; set; } = "";
}
