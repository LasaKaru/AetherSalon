using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Abstractions;

/// <summary>
/// Unit of work over the salon database. The desktop app creates one short-lived context per
/// operation through <see cref="IAppDbContextFactory"/> so screens never hold stale tracking state.
/// </summary>
public interface IAppDbContext : IDisposable, IAsyncDisposable
{
    DbSet<Branch> Branches { get; }
    DbSet<AppSetting> Settings { get; }
    DbSet<AuditLog> AuditLogs { get; }
    DbSet<Role> Roles { get; }

    DbSet<Staff> Staff { get; }
    DbSet<StaffWorkingHours> StaffWorkingHours { get; }
    DbSet<StaffTimeOff> StaffTimeOff { get; }
    DbSet<StaffServiceOverride> StaffServiceOverrides { get; }
    DbSet<TimeClockEntry> TimeClock { get; }
    DbSet<CommissionPlan> CommissionPlans { get; }
    DbSet<CommissionRule> CommissionRules { get; }
    DbSet<CommissionTier> CommissionTiers { get; }
    DbSet<CommissionEntry> CommissionEntries { get; }
    DbSet<TipAllocation> TipAllocations { get; }
    DbSet<Payout> Payouts { get; }

    DbSet<ServiceCategory> ServiceCategories { get; }
    DbSet<Service> Services { get; }
    DbSet<ServiceProductUsage> ServiceProductUsages { get; }
    DbSet<Promotion> Promotions { get; }

    DbSet<Client> Clients { get; }
    DbSet<Household> Households { get; }
    DbSet<ClientNote> ClientNotes { get; }
    DbSet<ColorFormula> ColorFormulas { get; }
    DbSet<ColorFormulaComponent> ColorFormulaComponents { get; }
    DbSet<ClientPhoto> ClientPhotos { get; }

    DbSet<Appointment> Appointments { get; }
    DbSet<AppointmentItem> AppointmentItems { get; }
    DbSet<RecurringSeries> RecurringSeries { get; }
    DbSet<WaitlistEntry> Waitlist { get; }

    DbSet<Ticket> Tickets { get; }
    DbSet<TicketLine> TicketLines { get; }
    DbSet<TicketLineUsage> TicketLineUsages { get; }
    DbSet<Payment> Payments { get; }

    DbSet<Product> Products { get; }
    DbSet<StockMovement> StockMovements { get; }
    DbSet<Supplier> Suppliers { get; }
    DbSet<PurchaseOrder> PurchaseOrders { get; }
    DbSet<PurchaseOrderLine> PurchaseOrderLines { get; }
    DbSet<GoodsReceivedNote> GoodsReceivedNotes { get; }
    DbSet<GrnLine> GrnLines { get; }

    DbSet<Package> Packages { get; }
    DbSet<PackageItem> PackageItems { get; }
    DbSet<ClientPackage> ClientPackages { get; }
    DbSet<ClientPackageItem> ClientPackageItems { get; }
    DbSet<MembershipPlan> MembershipPlans { get; }
    DbSet<ClientMembership> ClientMemberships { get; }
    DbSet<GiftCard> GiftCards { get; }
    DbSet<GiftCardTransaction> GiftCardTransactions { get; }
    DbSet<LoyaltyTransaction> LoyaltyTransactions { get; }

    DbSet<Expense> Expenses { get; }
    DbSet<DailyClose> DailyCloses { get; }
    DbSet<SavedReport> SavedReports { get; }
    DbSet<MessageLog> Messages { get; }
    DbSet<SyncOutboxEntry> SyncOutbox { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}

public interface IAppDbContextFactory
{
    IAppDbContext Create();
}
