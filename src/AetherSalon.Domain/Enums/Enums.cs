namespace AetherSalon.Domain.Enums;

public enum BusinessType { HairSalon, BeautyParlour, Spa, BarberShop, MultiService }

public enum AppointmentStatus { Booked, Confirmed, CheckedIn, InService, Completed, NoShow, Cancelled }

public enum AppointmentSource { Phone, WalkIn, Online, InPerson, Recurring, App }

public enum WaitlistStatus { Waiting, Notified, Seated, Left }

public enum TicketStatus { Open, PartiallyPaid, Paid, Voided, Refunded }

public enum TicketLineType { Service, Product, GiftCardSale, PackageSale, MembershipSale, Fee }

public enum PaymentMethod { Cash, Card, MobileWallet, BankTransfer, GiftCard, LoyaltyPoints, Deposit, HouseAccount }

public enum ProductKind { Retail, Backbar, Both }

public enum StockMovementType { Receipt, Sale, ServiceUsage, Adjustment, Wastage, StockTake, Return, TransferIn, TransferOut }

public enum PurchaseOrderStatus { Draft, Sent, PartiallyReceived, Received, Cancelled }

public enum GrnStatus { Draft, Posted }

public enum CommissionScope { AllServices, ServiceCategory, Service, AllRetail, ProductBrand, Product }

public enum CommissionValueType { Percentage, Fixed }

/// <summary>
/// Stepped = marginal brackets (like income tax). Sliding = the bracket reached applies
/// to the whole period's sales (trued-up at payout).
/// </summary>
public enum TierMode { None, Stepped, Sliding }

public enum TierAppliesTo { Services, Retail }

public enum TipDistributionMode
{
    /// <summary>Tip split in proportion to each staff member's service value on the ticket.</summary>
    ByServiceValue,
    /// <summary>Tip split equally among all service providers on the ticket.</summary>
    EqualSplit,
    /// <summary>Entire tip goes to the staff member with the highest service value.</summary>
    PrimaryProvider,
    /// <summary>A percentage goes to a shared pool (assistants/front desk), the rest by service value.</summary>
    PoolShare
}

public enum MessageChannel { Sms, WhatsApp, Email }

public enum MessageStatus { Queued, Sent, Failed }

public enum LoyaltyTransactionType { Earn, Redeem, Adjust, Expire, Bonus }

public enum GiftCardStatus { Active, Redeemed, Expired, Void }

public enum MembershipStatus { Active, Paused, Cancelled, Expired }

public enum PhotoKind { Profile, Before, After, Inspiration }

public enum Gender { Unspecified, Female, Male, NonBinary }

public enum DiscountType { Percentage, Fixed }

public enum SyncOperation { Upsert, Delete }
