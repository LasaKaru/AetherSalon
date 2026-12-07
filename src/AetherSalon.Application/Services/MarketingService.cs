using AetherSalon.Application.Abstractions;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

/// <summary>Packages, memberships, gift cards, promotions.</summary>
public class MarketingService
{
    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IAuditLogger _audit;
    private readonly IClock _clock;

    public MarketingService(IAppDbContextFactory factory, ISessionContext session, IAuditLogger audit, IClock clock)
    {
        _factory = factory;
        _session = session;
        _audit = audit;
        _clock = clock;
    }

    public async Task<List<Package>> GetPackagesAsync(bool activeOnly = true, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Packages.AsNoTracking().Include(p => p.Items).ThenInclude(i => i.Service)
            .Where(p => !p.IsDeleted && (!activeOnly || p.IsActive)).OrderBy(p => p.Name).ToListAsync(ct);
    }

    public async Task SavePackageAsync(Package package, CancellationToken ct = default)
    {
        Demand();
        if (package.Items.Count == 0) throw new BusinessRuleException("A package needs at least one service.");
        await using var db = _factory.Create();
        var existing = await db.Packages.Include(p => p.Items).FirstOrDefaultAsync(p => p.Id == package.Id, ct);
        if (existing is null)
        {
            foreach (var i in package.Items) { i.PackageId = package.Id; i.Service = null; }
            db.Packages.Add(package);
        }
        else
        {
            existing.Name = package.Name;
            existing.Description = package.Description;
            existing.Price = package.Price;
            existing.ValidityDays = package.ValidityDays;
            existing.IsActive = package.IsActive;
            db.PackageItems.RemoveRange(existing.Items);
            foreach (var i in package.Items)
                db.PackageItems.Add(new PackageItem { PackageId = existing.Id, ServiceId = i.ServiceId, Quantity = i.Quantity });
        }
        _audit.Log(db, "Package.Saved", nameof(Package), package.Id, package.Name);
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<MembershipPlan>> GetMembershipPlansAsync(bool activeOnly = true, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.MembershipPlans.AsNoTracking().Where(p => !p.IsDeleted && (!activeOnly || p.IsActive)).OrderBy(p => p.Name).ToListAsync(ct);
    }

    public async Task SaveMembershipPlanAsync(MembershipPlan plan, CancellationToken ct = default)
    {
        Demand();
        await using var db = _factory.Create();
        var existing = await db.MembershipPlans.FirstOrDefaultAsync(p => p.Id == plan.Id, ct);
        if (existing is null) db.MembershipPlans.Add(plan);
        else
        {
            existing.Name = plan.Name;
            existing.Description = plan.Description;
            existing.Fee = plan.Fee;
            existing.BillingIntervalMonths = plan.BillingIntervalMonths;
            existing.ServiceDiscountPercent = plan.ServiceDiscountPercent;
            existing.RetailDiscountPercent = plan.RetailDiscountPercent;
            existing.IncludedServiceId = plan.IncludedServiceId;
            existing.IncludedQuantityPerPeriod = plan.IncludedQuantityPerPeriod;
            existing.LoyaltyMultiplier = plan.LoyaltyMultiplier;
            existing.Color = plan.Color;
            existing.IsActive = plan.IsActive;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<(ClientMembership Membership, Client Client)>> GetActiveMembersAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var list = await db.ClientMemberships.AsNoTracking().Include(m => m.Plan).Where(m => m.Status == MembershipStatus.Active).ToListAsync(ct);
        var ids = list.Select(m => m.ClientId).ToList();
        var clients = await db.Clients.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        return list.Where(m => clients.ContainsKey(m.ClientId)).Select(m => (m, clients[m.ClientId])).ToList();
    }

    /// <summary>Memberships whose billing date has arrived: renew credits and roll the date forward.</summary>
    public async Task<List<ClientMembership>> RunMembershipRenewalsAsync(CancellationToken ct = default)
    {
        Demand();
        await using var db = _factory.Create();
        var today = _clock.Today;
        var due = await db.ClientMemberships.Include(m => m.Plan).Where(m => m.Status == MembershipStatus.Active && m.NextBillingDate <= today).ToListAsync(ct);
        foreach (var m in due)
        {
            while (m.NextBillingDate <= today) m.NextBillingDate = m.NextBillingDate.AddMonths(Math.Max(1, m.Plan?.BillingIntervalMonths ?? 1));
            m.CreditsRemaining = m.Plan?.IncludedQuantityPerPeriod ?? 0;
        }
        _audit.Log(db, "Membership.Renewals", nameof(ClientMembership), null, $"{due.Count} renewed");
        await db.SaveChangesAsync(ct);
        return due;
    }

    public async Task SetMembershipStatusAsync(Guid membershipId, MembershipStatus status, CancellationToken ct = default)
    {
        Demand();
        await using var db = _factory.Create();
        var m = await db.ClientMemberships.FirstAsync(x => x.Id == membershipId, ct);
        m.Status = status;
        if (status is MembershipStatus.Cancelled or MembershipStatus.Expired) m.EndDate = _clock.Today;
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<GiftCard>> GetGiftCardsAsync(string? search = null, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var q = db.GiftCards.AsNoTracking().Where(g => !g.IsDeleted);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToUpper();
            q = q.Where(g => g.Code.Contains(s) || g.RecipientName.ToUpper().Contains(s));
        }
        return await q.OrderByDescending(g => g.IssuedOn).Take(500).ToListAsync(ct);
    }

    public async Task<GiftCard?> GetGiftCardAsync(string code, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var c = code.Trim().ToUpperInvariant();
        return await db.GiftCards.AsNoTracking().Include(g => g.Transactions).FirstOrDefaultAsync(g => g.Code == c, ct);
    }

    /// <summary>Issue a complimentary card (sold cards are issued automatically at checkout).</summary>
    public async Task<GiftCard> IssueComplimentaryAsync(decimal value, string recipient, string reason, CancellationToken ct = default)
    {
        Demand();
        await using var db = _factory.Create();
        var card = new GiftCard
        {
            Code = CheckoutService.GenerateGiftCardCode(), InitialValue = value, Balance = value, IssuedOn = _clock.Today,
            ExpiresOn = _clock.Today.AddYears(1), RecipientName = recipient, Message = reason
        };
        card.Transactions.Add(new GiftCardTransaction { GiftCardId = card.Id, Amount = value, BalanceAfter = value, Date = _clock.Now, Note = $"Complimentary: {reason}" });
        db.GiftCards.Add(card);
        _audit.Log(db, "GiftCard.Complimentary", nameof(GiftCard), card.Id, $"{card.Code} {value:0.00}: {reason}");
        await db.SaveChangesAsync(ct);
        return card;
    }

    public async Task<List<Promotion>> GetPromotionsAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Promotions.AsNoTracking().Where(p => !p.IsDeleted).OrderByDescending(p => p.IsActive).ThenBy(p => p.Name).ToListAsync(ct);
    }

    public async Task SavePromotionAsync(Promotion promo, CancellationToken ct = default)
    {
        Demand();
        promo.Code = promo.Code.Trim().ToUpperInvariant();
        await using var db = _factory.Create();
        if (await db.Promotions.AnyAsync(p => p.Id != promo.Id && p.Code == promo.Code && !p.IsDeleted, ct))
            throw new BusinessRuleException($"Promo code {promo.Code} already exists.");
        var existing = await db.Promotions.FirstOrDefaultAsync(p => p.Id == promo.Id, ct);
        if (existing is null) db.Promotions.Add(promo);
        else
        {
            existing.Name = promo.Name;
            existing.Code = promo.Code;
            existing.Type = promo.Type;
            existing.Value = promo.Value;
            existing.AppliesToServices = promo.AppliesToServices;
            existing.AppliesToRetail = promo.AppliesToRetail;
            existing.MinimumSpend = promo.MinimumSpend;
            existing.StartsOn = promo.StartsOn;
            existing.EndsOn = promo.EndsOn;
            existing.MaxUses = promo.MaxUses;
            existing.IsActive = promo.IsActive;
        }
        await db.SaveChangesAsync(ct);
    }

    private void Demand()
    {
        var p = Permissions.For(Permissions.Modules.Marketing, Permissions.Actions.Edit);
        if (!_session.Has(p)) throw new PermissionDeniedException(p);
    }
}
