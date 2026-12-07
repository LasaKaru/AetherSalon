using System.Text.Json;
using AetherSalon.Application.Abstractions;
using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace AetherSalon.Infrastructure.Persistence;

public class AppDbContext : DbContext, IAppDbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Branch> Branches => Set<Branch>();
    public DbSet<AppSetting> Settings => Set<AppSetting>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<Staff> Staff => Set<Staff>();
    public DbSet<StaffWorkingHours> StaffWorkingHours => Set<StaffWorkingHours>();
    public DbSet<StaffTimeOff> StaffTimeOff => Set<StaffTimeOff>();
    public DbSet<StaffServiceOverride> StaffServiceOverrides => Set<StaffServiceOverride>();
    public DbSet<TimeClockEntry> TimeClock => Set<TimeClockEntry>();
    public DbSet<CommissionPlan> CommissionPlans => Set<CommissionPlan>();
    public DbSet<CommissionRule> CommissionRules => Set<CommissionRule>();
    public DbSet<CommissionTier> CommissionTiers => Set<CommissionTier>();
    public DbSet<CommissionEntry> CommissionEntries => Set<CommissionEntry>();
    public DbSet<TipAllocation> TipAllocations => Set<TipAllocation>();
    public DbSet<Payout> Payouts => Set<Payout>();
    public DbSet<ServiceCategory> ServiceCategories => Set<ServiceCategory>();
    public DbSet<Service> Services => Set<Service>();
    public DbSet<ServiceProductUsage> ServiceProductUsages => Set<ServiceProductUsage>();
    public DbSet<Promotion> Promotions => Set<Promotion>();
    public DbSet<Client> Clients => Set<Client>();
    public DbSet<Household> Households => Set<Household>();
    public DbSet<ClientNote> ClientNotes => Set<ClientNote>();
    public DbSet<ColorFormula> ColorFormulas => Set<ColorFormula>();
    public DbSet<ColorFormulaComponent> ColorFormulaComponents => Set<ColorFormulaComponent>();
    public DbSet<ClientPhoto> ClientPhotos => Set<ClientPhoto>();
    public DbSet<Appointment> Appointments => Set<Appointment>();
    public DbSet<AppointmentItem> AppointmentItems => Set<AppointmentItem>();
    public DbSet<RecurringSeries> RecurringSeries => Set<RecurringSeries>();
    public DbSet<WaitlistEntry> Waitlist => Set<WaitlistEntry>();
    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<TicketLine> TicketLines => Set<TicketLine>();
    public DbSet<TicketLineUsage> TicketLineUsages => Set<TicketLineUsage>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<StockMovement> StockMovements => Set<StockMovement>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();
    public DbSet<PurchaseOrderLine> PurchaseOrderLines => Set<PurchaseOrderLine>();
    public DbSet<GoodsReceivedNote> GoodsReceivedNotes => Set<GoodsReceivedNote>();
    public DbSet<GrnLine> GrnLines => Set<GrnLine>();
    public DbSet<Package> Packages => Set<Package>();
    public DbSet<PackageItem> PackageItems => Set<PackageItem>();
    public DbSet<ClientPackage> ClientPackages => Set<ClientPackage>();
    public DbSet<ClientPackageItem> ClientPackageItems => Set<ClientPackageItem>();
    public DbSet<MembershipPlan> MembershipPlans => Set<MembershipPlan>();
    public DbSet<ClientMembership> ClientMemberships => Set<ClientMembership>();
    public DbSet<GiftCard> GiftCards => Set<GiftCard>();
    public DbSet<GiftCardTransaction> GiftCardTransactions => Set<GiftCardTransaction>();
    public DbSet<LoyaltyTransaction> LoyaltyTransactions => Set<LoyaltyTransaction>();
    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<DailyClose> DailyCloses => Set<DailyClose>();
    public DbSet<SavedReport> SavedReports => Set<SavedReport>();
    public DbSet<MessageLog> Messages => Set<MessageLog>();
    public DbSet<SyncOutboxEntry> SyncOutbox => Set<SyncOutboxEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        // Decimal precision everywhere (SQL Server needs it; SQLite ignores it).
        foreach (var entity in b.Model.GetEntityTypes())
        foreach (var prop in entity.GetProperties().Where(p => p.ClrType == typeof(decimal) || p.ClrType == typeof(decimal?)))
        {
            prop.SetPrecision(18);
            prop.SetScale(4);
        }

        var listComparer = new ValueComparer<List<string>>(
            (a, c) => (a ?? new()).SequenceEqual(c ?? new()),
            v => v.Aggregate(0, (h, s) => HashCode.Combine(h, s.GetHashCode())),
            v => v.ToList());

        b.Entity<Role>().Property(r => r.Permissions)
            .HasConversion(v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                           v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new List<string>())
            .Metadata.SetValueComparer(listComparer);
        b.Entity<Role>().HasIndex(r => r.Name);

        b.Entity<AppSetting>().HasIndex(s => s.Key).IsUnique();

        b.Entity<Staff>(e =>
        {
            e.Ignore(s => s.FullName);
            e.Ignore(s => s.Initials);
            e.HasOne(s => s.Role).WithMany().HasForeignKey(s => s.RoleId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(s => s.CommissionPlan).WithMany().HasForeignKey(s => s.CommissionPlanId).OnDelete(DeleteBehavior.SetNull);
            e.HasMany(s => s.WorkingHours).WithOne().HasForeignKey(h => h.StaffId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(s => s.ServiceOverrides).WithOne().HasForeignKey(o => o.StaffId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CommissionPlan>(e =>
        {
            e.HasMany(p => p.Rules).WithOne().HasForeignKey(r => r.CommissionPlanId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(p => p.Tiers).WithOne().HasForeignKey(t => t.CommissionPlanId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CommissionEntry>().HasIndex(c => new { c.StaffId, c.Date });
        b.Entity<TipAllocation>().HasIndex(t => new { t.StaffId, t.Date });
        b.Entity<TimeClockEntry>().Ignore(t => t.HoursWorked);

        b.Entity<Service>(e =>
        {
            e.HasOne(s => s.Category).WithMany().HasForeignKey(s => s.CategoryId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(s => s.ProductUsages).WithOne().HasForeignKey(u => u.ServiceId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ServiceProductUsage>().HasOne(u => u.Product).WithMany().HasForeignKey(u => u.ProductId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Promotion>().HasIndex(p => p.Code);

        b.Entity<Client>(e =>
        {
            e.Ignore(c => c.FullName);
            e.Ignore(c => c.Initials);
            e.HasIndex(c => c.LastName);
            e.HasIndex(c => c.Phone);
            e.HasOne(c => c.PreferredStaff).WithMany().HasForeignKey(c => c.PreferredStaffId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(c => c.Household).WithMany(h => h.Members).HasForeignKey(c => c.HouseholdId).OnDelete(DeleteBehavior.SetNull);
            e.HasMany(c => c.Formulas).WithOne().HasForeignKey(f => f.ClientId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(c => c.Photos).WithOne().HasForeignKey(p => p.ClientId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(c => c.NotesHistory).WithOne().HasForeignKey(n => n.ClientId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ColorFormula>(e =>
        {
            e.Ignore(f => f.Summary);
            e.HasMany(f => f.Components).WithOne().HasForeignKey(c => c.ColorFormulaId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Appointment>(e =>
        {
            e.Ignore(a => a.ClientDisplayName);
            e.Ignore(a => a.TotalValue);
            e.Ignore(a => a.IsActive);
            e.HasIndex(a => a.Start);
            e.HasIndex(a => a.ClientId);
            e.HasOne(a => a.Client).WithMany().HasForeignKey(a => a.ClientId).OnDelete(DeleteBehavior.SetNull);
            e.HasMany(a => a.Items).WithOne(i => i.Appointment).HasForeignKey(i => i.AppointmentId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<AppointmentItem>(e =>
        {
            e.Ignore(i => i.End);
            e.HasOne(i => i.Service).WithMany().HasForeignKey(i => i.ServiceId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(i => i.Staff).WithMany().HasForeignKey(i => i.StaffId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(i => new { i.StaffId, i.Start });
        });
        b.Entity<WaitlistEntry>(e =>
        {
            e.Ignore(w => w.DisplayName);
            e.HasOne(w => w.Client).WithMany().HasForeignKey(w => w.ClientId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(w => w.Service).WithMany().HasForeignKey(w => w.ServiceId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<Ticket>(e =>
        {
            e.HasIndex(t => t.Number);
            e.HasIndex(t => t.ClosedAt);
            e.HasOne(t => t.Client).WithMany().HasForeignKey(t => t.ClientId).OnDelete(DeleteBehavior.SetNull);
            e.HasMany(t => t.Lines).WithOne().HasForeignKey(l => l.TicketId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.Payments).WithOne().HasForeignKey(p => p.TicketId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.TipAllocations).WithOne().HasForeignKey(a => a.TicketId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<TicketLine>(e =>
        {
            e.Ignore(l => l.IsDiscountable);
            e.HasMany(l => l.UsageOverrides).WithOne().HasForeignKey(u => u.TicketLineId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Payment>().HasIndex(p => p.PaidAt);

        b.Entity<Product>(e =>
        {
            e.Ignore(p => p.CostPerBaseUnit);
            e.Ignore(p => p.ContainersOnHand);
            e.Ignore(p => p.StockValue);
            e.Ignore(p => p.IsLowStock);
            e.Ignore(p => p.IsSellable);
            e.Ignore(p => p.IsBackbar);
            e.HasIndex(p => p.Sku);
            e.HasIndex(p => p.Barcode);
            e.HasOne(p => p.Supplier).WithMany().HasForeignKey(p => p.SupplierId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<StockMovement>(e =>
        {
            e.Ignore(m => m.Value);
            e.HasIndex(m => new { m.ProductId, m.Date });
            e.HasOne(m => m.Product).WithMany().HasForeignKey(m => m.ProductId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<PurchaseOrder>(e =>
        {
            e.Ignore(p => p.Total);
            e.HasOne(p => p.Supplier).WithMany().HasForeignKey(p => p.SupplierId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(p => p.Lines).WithOne().HasForeignKey(l => l.PurchaseOrderId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<PurchaseOrderLine>(e =>
        {
            e.Ignore(l => l.LineTotal);
            e.Ignore(l => l.Outstanding);
            e.HasOne(l => l.Product).WithMany().HasForeignKey(l => l.ProductId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<GoodsReceivedNote>(e =>
        {
            e.Ignore(g => g.Total);
            e.HasOne(g => g.Supplier).WithMany().HasForeignKey(g => g.SupplierId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(g => g.PurchaseOrder).WithMany().HasForeignKey(g => g.PurchaseOrderId).OnDelete(DeleteBehavior.SetNull);
            e.HasMany(g => g.Lines).WithOne().HasForeignKey(l => l.GoodsReceivedNoteId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<GrnLine>(e =>
        {
            e.Ignore(l => l.LineTotal);
            e.HasOne(l => l.Product).WithMany().HasForeignKey(l => l.ProductId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Package>().HasMany(p => p.Items).WithOne().HasForeignKey(i => i.PackageId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<PackageItem>().HasOne(i => i.Service).WithMany().HasForeignKey(i => i.ServiceId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClientPackage>(e =>
        {
            e.Ignore(p => p.RemainingSessions);
            e.HasOne(p => p.Package).WithMany().HasForeignKey(p => p.PackageId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(p => p.Items).WithOne().HasForeignKey(i => i.ClientPackageId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(p => p.ClientId);
        });
        b.Entity<ClientPackageItem>().Ignore(i => i.Remaining);
        b.Entity<ClientMembership>(e =>
        {
            e.HasOne(m => m.Plan).WithMany().HasForeignKey(m => m.MembershipPlanId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(m => m.ClientId);
        });
        b.Entity<GiftCard>(e =>
        {
            e.HasIndex(g => g.Code).IsUnique();
            e.HasMany(g => g.Transactions).WithOne().HasForeignKey(t => t.GiftCardId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<LoyaltyTransaction>().HasIndex(l => l.ClientId);

        b.Entity<DailyClose>().HasIndex(d => d.BusinessDate);
        b.Entity<AuditLog>().HasIndex(a => a.TimestampUtc);
        b.Entity<SyncOutboxEntry>(e =>
        {
            e.HasKey(o => o.Id);
            e.HasIndex(o => o.SentAtUtc);
        });
    }

    /// <summary>
    /// Stamps audit columns and versions, and journals every change into the sync outbox in the
    /// same transaction, so nothing written offline is ever lost before it reaches head office.
    /// </summary>
    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        StampAndJournal();
        return await base.SaveChangesAsync(cancellationToken);
    }

    public override int SaveChanges()
    {
        StampAndJournal();
        return base.SaveChanges();
    }

    /// <summary>Set to false while applying changes pulled from the server (avoids echoing them back).</summary>
    public bool JournalChanges { get; set; } = true;

    private static readonly HashSet<Type> NotSynced = new() { typeof(SyncOutboxEntry), typeof(AuditLog) };

    private void StampAndJournal()
    {
        var now = DateTime.UtcNow;
        var journal = new List<SyncOutboxEntry>();
        foreach (var entry in ChangeTracker.Entries<Entity>().ToList())
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    if (entry.Entity.CreatedAtUtc == default) entry.Entity.CreatedAtUtc = now;
                    entry.Entity.UpdatedAtUtc = now;
                    entry.Entity.Version = Math.Max(1, entry.Entity.Version);
                    break;
                case EntityState.Modified:
                    if (JournalChanges)
                    {
                        entry.Entity.UpdatedAtUtc = now;
                        entry.Entity.Version++;
                    }
                    break;
                case EntityState.Deleted:
                    break;
                default:
                    continue;
            }

            if (!JournalChanges || NotSynced.Contains(entry.Entity.GetType())) continue;
            journal.Add(new SyncOutboxEntry
            {
                EntityType = entry.Entity.GetType().Name,
                EntityId = entry.Entity.Id,
                Operation = entry.State == EntityState.Deleted ? Domain.Enums.SyncOperation.Delete : Domain.Enums.SyncOperation.Upsert,
                PayloadJson = entry.State == EntityState.Deleted ? "" : SerializeScalars(entry),
                EntityVersion = entry.Entity.Version,
                CreatedAtUtc = now
            });
        }
        if (journal.Count > 0) SyncOutbox.AddRange(journal);
    }

    private static string SerializeScalars(EntityEntry entry)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var p in entry.Properties)
        {
            var value = p.CurrentValue;
            if (p.Metadata.GetValueConverter() is { } converter && value is not null) value = converter.ConvertToProvider(value);
            dict[p.Metadata.Name] = value;
        }
        return JsonSerializer.Serialize(dict);
    }
}
