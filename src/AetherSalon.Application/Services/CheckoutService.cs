using System.Security.Cryptography;
using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Calculations;
using AetherSalon.Application.Settings;
using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

public sealed record ClientWallet(
    Client? Client,
    IReadOnlyList<ClientPackage> Packages,
    ClientMembership? Membership,
    int LoyaltyPoints,
    decimal LoyaltyValue);

public sealed record CheckoutCompletion(Ticket Ticket, bool IsFullyPaid, decimal ChangeDue, int PointsEarned);

/// <summary>
/// The POS engine. Tickets are edited in memory (fast, no DB round-trips while the client is at the
/// desk) and persisted atomically by <see cref="SaveAsync"/>, which also applies every side effect:
/// stock deduction, commissions, tip allocation, loyalty, packages, gift cards and client stats.
/// </summary>
public class CheckoutService
{
    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IAuditLogger _audit;
    private readonly IClock _clock;
    private readonly ISettingsService _settings;

    public CheckoutService(IAppDbContextFactory factory, ISessionContext session, IAuditLogger audit, IClock clock, ISettingsService settings)
    {
        _factory = factory;
        _session = session;
        _audit = audit;
        _clock = clock;
        _settings = settings;
    }

    private BusinessSettings S => _settings.Current;

    // ───────────────────────────── Opening tickets ─────────────────────────────

    public async Task<Ticket> NewTicketAsync(Guid? clientId, CancellationToken ct = default)
    {
        var ticket = new Ticket
        {
            BranchId = _session.BranchId,
            ClientId = clientId,
            CashierId = _session.CurrentStaff?.Id ?? Guid.Empty,
            OpenedAt = _clock.Now,
            PricesIncludeTax = S.PricesIncludeTax
        };
        if (clientId is not null)
        {
            await using var db = _factory.Create();
            ticket.Client = await db.Clients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == clientId, ct);
        }
        return ticket;
    }

    /// <summary>Opens the checkout for an appointment with its services and stylists pre-filled.</summary>
    public async Task<Ticket> OpenFromAppointmentAsync(Guid appointmentId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var appt = await db.Appointments.AsNoTracking()
            .Include(a => a.Client)
            .Include(a => a.Items).ThenInclude(i => i.Service)
            .Include(a => a.Items).ThenInclude(i => i.Staff)
            .AsSplitQuery()
            .FirstOrDefaultAsync(a => a.Id == appointmentId, ct) ?? throw new BusinessRuleException("Appointment not found.");

        if (appt.TicketId is { } existingId)
        {
            var existing = await GetAsync(existingId, ct);
            if (existing is not null) return existing;
        }

        var membership = appt.ClientId is null ? null : await ActiveMembershipAsync(db, appt.ClientId.Value, ct);
        var ticket = await NewTicketAsync(appt.ClientId, ct);
        ticket.AppointmentId = appt.Id;
        ticket.Client = appt.Client;

        foreach (var item in appt.Items.OrderBy(i => i.SortOrder))
        {
            if (item.Service is null) continue;
            AddService(ticket, item.Service, item.Staff, item.Price, membership);
        }

        if (appt.DepositPaid > 0)
        {
            ticket.Payments.Add(new Payment
            {
                TicketId = ticket.Id,
                Method = PaymentMethod.Deposit,
                Amount = appt.DepositPaid,
                Tendered = appt.DepositPaid,
                Reference = $"Deposit ({appt.DepositMethod})",
                TakenById = appt.BookedById ?? ticket.CashierId,
                PaidAt = _clock.Now
            });
        }
        TicketCalculator.Recalculate(ticket);
        return ticket;
    }

    public async Task<Ticket?> GetAsync(Guid ticketId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var t = await db.Tickets.AsNoTracking()
            .Include(x => x.Client)
            .Include(x => x.Lines).ThenInclude(l => l.UsageOverrides)
            .Include(x => x.Payments)
            .Include(x => x.TipAllocations)
            .AsSplitQuery()
            .FirstOrDefaultAsync(x => x.Id == ticketId, ct);
        if (t is not null) t.Lines = t.Lines.OrderBy(l => l.SortOrder).ToList();
        return t;
    }

    public async Task<List<Ticket>> GetOpenTicketsAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Tickets.AsNoTracking().Include(t => t.Client)
            .Where(t => !t.IsDeleted && (t.Status == TicketStatus.Open || t.Status == TicketStatus.PartiallyPaid))
            .OrderBy(t => t.OpenedAt).ToListAsync(ct);
    }

    public async Task<List<Ticket>> ListAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Tickets.AsNoTracking().Include(t => t.Client).Include(t => t.Payments)
            .Where(t => !t.IsDeleted && t.OpenedAt >= from && t.OpenedAt < to)
            .OrderByDescending(t => t.OpenedAt).ToListAsync(ct);
    }

    // ───────────────────────────── Building the ticket ─────────────────────────────

    public TicketLine AddService(Ticket ticket, Service service, Staff? staff, decimal? price = null, ClientMembership? membership = null)
    {
        var line = new TicketLine
        {
            TicketId = ticket.Id,
            Type = TicketLineType.Service,
            ItemId = service.Id,
            Description = service.Name,
            Category = service.Category?.Name ?? "",
            StaffId = staff?.Id,
            StaffName = staff?.FullName ?? "",
            Quantity = 1,
            UnitPrice = price ?? service.Price,
            TaxRate = service.TaxRate,
            SortOrder = ticket.Lines.Count
        };
        ApplyMembershipDiscount(line, membership);
        ticket.Lines.Add(line);
        TicketCalculator.Recalculate(ticket);
        return line;
    }

    public TicketLine AddProduct(Ticket ticket, Product product, Staff? soldBy, decimal quantity = 1, ClientMembership? membership = null)
    {
        if (!product.IsSellable) throw new BusinessRuleException($"{product.Name} is a backbar item and can't be sold.");
        var existing = ticket.Lines.FirstOrDefault(l => l.Type == TicketLineType.Product && l.ItemId == product.Id && l.StaffId == soldBy?.Id && l.LineDiscountType is null);
        if (existing is not null)
        {
            existing.Quantity += quantity;
            TicketCalculator.Recalculate(ticket);
            return existing;
        }
        var line = new TicketLine
        {
            TicketId = ticket.Id,
            Type = TicketLineType.Product,
            ItemId = product.Id,
            Description = product.Name,
            Category = product.Brand,
            StaffId = soldBy?.Id,
            StaffName = soldBy?.FullName ?? "",
            Quantity = quantity,
            UnitPrice = product.RetailPrice,
            TaxRate = product.TaxRate,
            SortOrder = ticket.Lines.Count
        };
        ApplyMembershipDiscount(line, membership);
        ticket.Lines.Add(line);
        TicketCalculator.Recalculate(ticket);
        return line;
    }

    public TicketLine AddGiftCardSale(Ticket ticket, decimal amount, string recipient, string? code = null)
    {
        if (amount <= 0) throw new BusinessRuleException("Gift card value must be positive.");
        var line = new TicketLine
        {
            TicketId = ticket.Id,
            Type = TicketLineType.GiftCardSale,
            Description = string.IsNullOrWhiteSpace(recipient) ? "Gift card" : $"Gift card for {recipient}",
            Category = "Gift cards",
            Reference = string.IsNullOrWhiteSpace(code) ? GenerateGiftCardCode() : code.Trim().ToUpperInvariant(),
            Quantity = 1,
            UnitPrice = Money.Round(amount),
            TaxRate = 0, // gift cards are a liability, not a taxable sale
            SortOrder = ticket.Lines.Count
        };
        ticket.Lines.Add(line);
        TicketCalculator.Recalculate(ticket);
        return line;
    }

    public TicketLine AddPackageSale(Ticket ticket, Package package)
    {
        if (ticket.ClientId is null) throw new BusinessRuleException("Select a client before selling a package.");
        var line = new TicketLine
        {
            TicketId = ticket.Id, Type = TicketLineType.PackageSale, ItemId = package.Id,
            Description = package.Name, Category = "Packages", Quantity = 1, UnitPrice = package.Price,
            TaxRate = S.DefaultTaxRate, SortOrder = ticket.Lines.Count
        };
        ticket.Lines.Add(line);
        TicketCalculator.Recalculate(ticket);
        return line;
    }

    public TicketLine AddMembershipSale(Ticket ticket, MembershipPlan plan)
    {
        if (ticket.ClientId is null) throw new BusinessRuleException("Select a client before selling a membership.");
        var line = new TicketLine
        {
            TicketId = ticket.Id, Type = TicketLineType.MembershipSale, ItemId = plan.Id,
            Description = $"{plan.Name} membership", Category = "Memberships", Quantity = 1, UnitPrice = plan.Fee,
            TaxRate = S.DefaultTaxRate, SortOrder = ticket.Lines.Count
        };
        ticket.Lines.Add(line);
        TicketCalculator.Recalculate(ticket);
        return line;
    }

    public void RemoveLine(Ticket ticket, TicketLine line)
    {
        ticket.Lines.Remove(line);
        for (var i = 0; i < ticket.Lines.Count; i++) ticket.Lines[i].SortOrder = i;
        TicketCalculator.Recalculate(ticket);
    }

    public void ApplyManualDiscount(Ticket ticket, DiscountType? type, decimal value, string reason)
    {
        if (type is not null && value > 0 && !_session.Has(Permissions.CheckoutDiscount))
            throw new PermissionDeniedException(Permissions.CheckoutDiscount);
        ticket.DiscountType = value > 0 ? type : null;
        ticket.DiscountValue = value > 0 ? value : 0;
        ticket.DiscountReason = reason;
        ticket.PromotionId = null;
        TicketCalculator.Recalculate(ticket);
    }

    public void ApplyLineDiscount(Ticket ticket, TicketLine line, DiscountType? type, decimal value, string reason)
    {
        if (type is not null && value > 0 && !_session.Has(Permissions.CheckoutDiscount))
            throw new PermissionDeniedException(Permissions.CheckoutDiscount);
        line.LineDiscountType = value > 0 ? type : null;
        line.LineDiscountValue = value > 0 ? value : 0;
        line.DiscountReason = reason;
        TicketCalculator.Recalculate(ticket);
    }

    public async Task<Promotion> ApplyPromotionAsync(Ticket ticket, string code, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var normalized = code.Trim().ToUpperInvariant();
        var promos = await db.Promotions.AsNoTracking().Where(p => !p.IsDeleted && p.IsActive).ToListAsync(ct);
        var promo = promos.FirstOrDefault(p => p.Code.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                    ?? throw new BusinessRuleException("That promo code doesn't exist.");
        if (!promo.IsValidOn(_clock.Today)) throw new BusinessRuleException("That promo code has expired or reached its limit.");

        TicketCalculator.Recalculate(ticket);
        var eligibleSpend = ticket.Lines.Where(l => l.IsDiscountable &&
            (l.Type == TicketLineType.Service && promo.AppliesToServices || l.Type == TicketLineType.Product && promo.AppliesToRetail))
            .Sum(l => l.Gross - l.LineDiscount);
        if (eligibleSpend < promo.MinimumSpend)
            throw new BusinessRuleException($"Minimum spend for this promotion is {S.FormatMoney(promo.MinimumSpend)}.");

        if (promo.AppliesToServices && promo.AppliesToRetail)
        {
            ticket.DiscountType = promo.Type;
            ticket.DiscountValue = promo.Value;
        }
        else
        {
            // Restricted promos become line discounts on the eligible lines.
            foreach (var l in ticket.Lines.Where(l => l.IsDiscountable))
            {
                var eligible = l.Type == TicketLineType.Service ? promo.AppliesToServices : promo.AppliesToRetail;
                if (!eligible) continue;
                l.LineDiscountType = DiscountType.Percentage;
                l.LineDiscountValue = promo.Type == DiscountType.Percentage ? promo.Value
                    : Math.Min(1, promo.Value / Math.Max(0.01m, eligibleSpend));
                l.DiscountReason = promo.Name;
            }
        }
        ticket.PromotionId = promo.Id;
        ticket.DiscountReason = promo.Name;
        TicketCalculator.Recalculate(ticket);
        return promo;
    }

    public void SetTip(Ticket ticket, decimal amount)
    {
        ticket.TipTotal = Money.Round(Math.Max(0, amount));
        ticket.TipAllocations.Clear();
        TicketCalculator.Recalculate(ticket);
    }

    public decimal TipFromPercent(Ticket ticket, decimal percent)
    {
        TicketCalculator.Recalculate(ticket);
        return Money.Round(TicketCalculator.TipBase(ticket, S.TipOnPreTax) * percent);
    }

    /// <summary>Preview of how the tip will be split (shown on the payment screen and editable).</summary>
    public IReadOnlyList<TipShare> PreviewTipSplit(Ticket ticket) =>
        TipDistributor.Distribute(ticket.TipTotal, ticket.Lines, S.TipMode, S.TipPoolPercent);

    public async Task<ClientWallet> GetWalletAsync(Guid clientId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var client = await db.Clients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == clientId, ct);
        var today = _clock.Today;
        var packages = await db.ClientPackages.AsNoTracking().Include(p => p.Items)
            .Where(p => p.ClientId == clientId && !p.IsDeleted && p.ExpiresOn >= today).ToListAsync(ct);
        var membership = await ActiveMembershipAsync(db, clientId, ct);
        var points = client?.LoyaltyPoints ?? 0;
        return new ClientWallet(client, packages.Where(p => p.RemainingSessions > 0).ToList(), membership, points,
            LoyaltyCalculator.RedemptionValue(points, S.LoyaltyPointValue));
    }

    public void RedeemPackage(Ticket ticket, TicketLine line, ClientPackageItem item)
    {
        if (line.Type != TicketLineType.Service || line.ItemId != item.ServiceId)
            throw new BusinessRuleException("That package doesn't cover this service.");
        var alreadyOnTicket = ticket.Lines.Count(l => l.ClientPackageItemId == item.Id && l != line);
        if (item.Remaining - alreadyOnTicket < line.Quantity) throw new BusinessRuleException("No sessions left on this package.");
        line.ClientPackageItemId = item.Id;
        line.LineDiscountType = null;
        line.LineDiscountValue = 0;
        line.DiscountReason = "Package";
        TicketCalculator.Recalculate(ticket);
    }

    public void UnredeemPackage(Ticket ticket, TicketLine line)
    {
        line.ClientPackageItemId = null;
        line.DiscountReason = "";
        TicketCalculator.Recalculate(ticket);
    }

    /// <summary>Validates and adds a tender. Gift card/loyalty balances are checked now and deducted on save.</summary>
    public async Task<Payment> AddPaymentAsync(Ticket ticket, PaymentMethod method, decimal amount, string reference = "", CancellationToken ct = default)
    {
        TicketCalculator.Recalculate(ticket);
        if (ticket.Lines.Count == 0) throw new BusinessRuleException("Add something to the ticket first.");

        switch (method)
        {
            case PaymentMethod.GiftCard:
            {
                await using var db = _factory.Create();
                var code = reference.Trim().ToUpperInvariant();
                var card = await db.GiftCards.AsNoTracking().FirstOrDefaultAsync(g => g.Code == code, ct)
                           ?? throw new BusinessRuleException("Gift card not found.");
                if (!card.IsUsable(_clock.Today)) throw new BusinessRuleException("This gift card is expired, void or empty.");
                var pending = ticket.Payments.Where(p => p.Method == PaymentMethod.GiftCard && p.Reference == code && !p.IsVoided).Sum(p => p.Amount);
                var available = card.Balance - pending;
                if (available <= 0) throw new BusinessRuleException("This gift card has no balance left.");
                amount = Math.Min(amount, available);
                reference = code;
                break;
            }
            case PaymentMethod.LoyaltyPoints:
            {
                if (ticket.ClientId is null) throw new BusinessRuleException("Select a client to redeem points.");
                await using var db = _factory.Create();
                var client = await db.Clients.AsNoTracking().FirstAsync(c => c.Id == ticket.ClientId, ct);
                var pendingPts = ticket.Payments.Where(p => p.Method == PaymentMethod.LoyaltyPoints && !p.IsVoided)
                    .Sum(p => int.TryParse(p.Reference, out var n) ? n : 0);
                var points = LoyaltyCalculator.PointsToCover(Math.Min(amount, ticket.Balance), client.LoyaltyPoints - pendingPts,
                    S.LoyaltyPointValue, S.LoyaltyMinimumRedeem);
                if (points <= 0) throw new BusinessRuleException($"Need at least {S.LoyaltyMinimumRedeem} points to redeem.");
                amount = Math.Min(ticket.Balance, LoyaltyCalculator.RedemptionValue(points, S.LoyaltyPointValue));
                reference = points.ToString();
                break;
            }
        }

        return TicketCalculator.AddPayment(ticket, method, amount, reference, _session.CurrentStaff?.Id ?? Guid.Empty, _clock.Now);
    }

    public void RemovePayment(Ticket ticket, Payment payment, bool persisted)
    {
        if (persisted) throw new BusinessRuleException("Saved payments can only be reversed by voiding the ticket.");
        ticket.Payments.Remove(payment);
        TicketCalculator.Recalculate(ticket);
    }

    // ───────────────────────────── Persisting ─────────────────────────────

    /// <summary>
    /// Saves the ticket. If fully paid, it is closed and all side effects are applied once.
    /// Partially paid tickets stay open with the balance tracked.
    /// </summary>
    public async Task<CheckoutCompletion> SaveAsync(Ticket draft, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.For(Permissions.Modules.Checkout, Permissions.Actions.Create)))
            throw new PermissionDeniedException("Checkout.Create");
        TicketCalculator.Recalculate(draft);
        if (draft.Lines.Count == 0) throw new BusinessRuleException("The ticket is empty.");
        if (draft.Lines.Any(l => l.Type is TicketLineType.PackageSale or TicketLineType.MembershipSale) && draft.ClientId is null)
            throw new BusinessRuleException("A client is required for package or membership sales.");

        await using var db = _factory.Create();
        var now = _clock.Now;

        var existing = await db.Tickets
            .Include(t => t.Lines).ThenInclude(l => l.UsageOverrides)
            .Include(t => t.Payments).Include(t => t.TipAllocations)
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.Id == draft.Id, ct);

        if (existing is { Status: TicketStatus.Paid or TicketStatus.Voided or TicketStatus.Refunded })
            throw new BusinessRuleException("This ticket is already closed.");

        var manualTips = draft.TipAllocations.ToList();
        var persistedPaymentIds = existing?.Payments.Select(p => p.Id).ToHashSet() ?? new HashSet<Guid>();
        var newPayments = draft.Payments.Where(p => !persistedPaymentIds.Contains(p.Id) && !p.IsVoided).ToList();

        Ticket target;
        if (existing is null)
        {
            target = draft;
            target.Client = null;
            target.Number = await NextTicketNumberAsync(db, now, ct);
            target.BranchId = _session.BranchId;
            target.CashierId = _session.CurrentStaff?.Id ?? target.CashierId;
            target.TipAllocations.Clear();
            db.Tickets.Add(target);
        }
        else
        {
            target = existing;
            CopyScalars(draft, target);
            db.TicketLines.RemoveRange(existing.Lines);
            var newLines = draft.Lines.Select(CloneLine).ToList();
            target.Lines.Clear();
            foreach (var l in newLines) { l.TicketId = target.Id; db.TicketLines.Add(l); if (!target.Lines.Contains(l)) target.Lines.Add(l); }
            foreach (var p in newPayments) { p.TicketId = target.Id; db.Payments.Add(p); if (!target.Payments.Contains(p)) target.Payments.Add(p); }
            db.TipAllocations.RemoveRange(existing.TipAllocations);
            target.TipAllocations.Clear();
        }

        await ApplyPaymentSideEffectsAsync(db, target, newPayments, ct);
        TicketCalculator.Recalculate(target);

        var pointsEarned = 0;
        if (target.Balance <= 0)
        {
            target.Status = TicketStatus.Paid;
            target.ClosedAt = now;
            pointsEarned = await ApplyCompletionAsync(db, target, manualTips, ct);
            _audit.Log(db, "Ticket.Paid", nameof(Ticket), target.Id, $"{target.Number} {S.FormatMoney(target.Total)}");
        }
        else
        {
            _audit.Log(db, "Ticket.Saved", nameof(Ticket), target.Id, $"{target.Number} balance {S.FormatMoney(target.Balance)}");
        }

        if (target.AppointmentId is { } apptId)
        {
            var appt = await db.Appointments.FirstOrDefaultAsync(a => a.Id == apptId, ct);
            if (appt is not null)
            {
                appt.TicketId = target.Id;
                if (target.Status == TicketStatus.Paid)
                {
                    appt.Status = AppointmentStatus.Completed;
                    appt.CompletedAtUtc ??= _clock.UtcNow;
                }
            }
        }

        await db.SaveChangesAsync(ct);
        var change = newPayments.Where(p => p.Method == PaymentMethod.Cash).Sum(p => p.Change);
        return new CheckoutCompletion(target, target.Status == TicketStatus.Paid, change, pointsEarned);
    }

    private async Task ApplyPaymentSideEffectsAsync(IAppDbContext db, Ticket ticket, List<Payment> payments, CancellationToken ct)
    {
        foreach (var p in payments)
        {
            switch (p.Method)
            {
                case PaymentMethod.GiftCard:
                {
                    var card = await db.GiftCards.FirstOrDefaultAsync(g => g.Code == p.Reference, ct)
                               ?? throw new BusinessRuleException($"Gift card {p.Reference} not found.");
                    if (card.Balance < p.Amount) throw new BusinessRuleException($"Gift card {card.Code} only has {S.FormatMoney(card.Balance)} left.");
                    card.Balance -= p.Amount;
                    if (card.Balance <= 0) card.Status = GiftCardStatus.Redeemed;
                    db.GiftCardTransactions.Add(new GiftCardTransaction
                    {
                        GiftCardId = card.Id, Amount = -p.Amount, BalanceAfter = card.Balance, TicketId = ticket.Id,
                        Date = _clock.Now, Note = $"Ticket {ticket.Number}"
                    });
                    break;
                }
                case PaymentMethod.LoyaltyPoints:
                {
                    var points = int.Parse(p.Reference);
                    var client = await db.Clients.FirstAsync(c => c.Id == ticket.ClientId, ct);
                    if (client.LoyaltyPoints < points) throw new BusinessRuleException("Not enough loyalty points.");
                    client.LoyaltyPoints -= points;
                    ticket.LoyaltyPointsRedeemed += points;
                    db.LoyaltyTransactions.Add(new LoyaltyTransaction
                    {
                        ClientId = client.Id, Type = LoyaltyTransactionType.Redeem, Points = -points,
                        BalanceAfter = client.LoyaltyPoints, TicketId = ticket.Id, Date = _clock.Now, Note = $"Ticket {ticket.Number}"
                    });
                    break;
                }
            }
        }
    }

    /// <summary>Applies every once-per-sale side effect. Returns loyalty points earned.</summary>
    private async Task<int> ApplyCompletionAsync(IAppDbContext db, Ticket t, IReadOnlyCollection<TipAllocation> manualTips, CancellationToken ct)
    {
        var now = _clock.Now;
        var lines = t.Lines.ToList();

        // ── Inventory: retail sales and backbar consumption ──
        var serviceIds = lines.Where(l => l.Type == TicketLineType.Service && l.ItemId != null).Select(l => l.ItemId!.Value).Distinct().ToList();
        var services = await db.Services.AsNoTracking().Include(s => s.ProductUsages)
            .Where(s => serviceIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var productIds = lines.Where(l => l.Type == TicketLineType.Product && l.ItemId != null).Select(l => l.ItemId!.Value)
            .Concat(services.Values.SelectMany(s => s.ProductUsages).Select(u => u.ProductId))
            .Concat(lines.SelectMany(l => l.UsageOverrides).Select(u => u.ProductId))
            .Distinct().ToList();
        var products = await db.Products.Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

        foreach (var line in lines)
        {
            line.Cost = 0;
            if (line.Type == TicketLineType.Product && line.ItemId is { } pid && products.TryGetValue(pid, out var product))
            {
                var qty = line.Quantity * (product.ContainerSize <= 0 ? 1 : product.ContainerSize);
                line.Cost = Money.Round(qty * product.CostPerBaseUnit);
                Move(db, product, StockMovementType.Sale, -qty, t, $"Sold on {t.Number}");
            }
            else if (line.Type == TicketLineType.Service && line.ItemId is { } sid)
            {
                var usages = line.UsageOverrides.Count > 0
                    ? line.UsageOverrides.Select(u => (u.ProductId, u.Quantity))
                    : services.TryGetValue(sid, out var svc)
                        ? svc.ProductUsages.Select(u => (u.ProductId, u.Quantity * line.Quantity))
                        : Enumerable.Empty<(Guid, decimal)>();
                foreach (var (productId, qty) in usages)
                {
                    if (!products.TryGetValue(productId, out var p) || qty <= 0) continue;
                    line.Cost += Money.Round(qty * p.CostPerBaseUnit);
                    Move(db, p, StockMovementType.ServiceUsage, -qty, t, $"{line.Description} on {t.Number}");
                }
            }
        }

        // ── Commissions ──
        var staffIds = lines.SelectMany(l => new[] { l.StaffId, l.AssistantStaffId }).Where(id => id != null).Select(id => id!.Value).Distinct().ToList();
        var staff = await db.Staff.AsNoTracking().Include(s => s.CommissionPlan!).ThenInclude(p => p.Rules)
            .Include(s => s.CommissionPlan!).ThenInclude(p => p.Tiers)
            .Where(s => staffIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var periodStart = CommissionPeriodStart(now);
        var prior = (await db.CommissionEntries.AsNoTracking()
                .Where(c => staffIds.Contains(c.StaffId) && c.Date >= periodStart && !c.IsDeleted)
                .Select(c => new { c.StaffId, c.LineType, c.Basis }).ToListAsync(ct))
            .GroupBy(c => (c.StaffId, c.LineType)).ToDictionary(g => g.Key, g => g.Sum(x => x.Basis));
        var productBrands = products.Values.ToDictionary(p => p.Id, p => p.Brand);

        foreach (var line in lines.Where(l => l.Type is TicketLineType.Service or TicketLineType.Product && l.StaffId != null))
        {
            line.CommissionAmount = 0;
            var assistantShare = line.AssistantStaffId is null ? 0 : Math.Clamp(line.AssistantShare, 0, 1);
            var shares = new List<(Guid StaffId, decimal Share)> { (line.StaffId!.Value, 1 - assistantShare) };
            if (assistantShare > 0) shares.Add((line.AssistantStaffId!.Value, assistantShare));

            foreach (var (staffId, share) in shares)
            {
                if (share <= 0 || !staff.TryGetValue(staffId, out var member)) continue;
                var input = new CommissionLineInput(
                    line.Type, line.ItemId,
                    line.ItemId is { } iid && services.TryGetValue(iid, out var sv) ? sv.CategoryId : null,
                    line.ItemId is { } pid2 && productBrands.TryGetValue(pid2, out var brand) ? brand : null,
                    line.Quantity * share,
                    line.NetExTax * share,
                    line.Cost * share,
                    line.ClientPackageItemId is not null,
                    line.UnitPrice);
                var key = (staffId, line.Type);
                var ptd = prior.GetValueOrDefault(key);
                var result = CommissionCalculator.Calculate(member.CommissionPlan, input, ptd);
                prior[key] = ptd + result.Basis;
                if (result.Amount == 0 && result.Basis == 0) continue;
                line.CommissionAmount += result.Amount;
                db.CommissionEntries.Add(new CommissionEntry
                {
                    BranchId = t.BranchId, StaffId = staffId, TicketId = t.Id, TicketLineId = line.Id, Date = now,
                    LineType = line.Type, Description = $"{line.Description} · {result.RuleDescription}",
                    Basis = result.Basis, Rate = result.Rate, Amount = result.Amount
                });
            }
        }

        // ── Tips ──
        IEnumerable<(Guid? StaffId, decimal Amount)> tipShares;
        if (manualTips.Count > 0 && manualTips.Sum(m => m.Amount) == t.TipTotal)
            tipShares = manualTips.Select(m => (m.StaffId, m.Amount));
        else
            tipShares = TipDistributor.Distribute(t.TipTotal, lines, S.TipMode, S.TipPoolPercent).Select(s => (s.StaffId, s.Amount));
        foreach (var (staffId, amount) in tipShares)
        {
            var alloc = new TipAllocation { BranchId = t.BranchId, TicketId = t.Id, StaffId = staffId, Amount = amount, Date = now };
            db.TipAllocations.Add(alloc);
        }

        // ── Products sold: gift cards, packages, memberships ──
        foreach (var line in lines)
        {
            switch (line.Type)
            {
                case TicketLineType.GiftCardSale:
                {
                    var code = string.IsNullOrWhiteSpace(line.Reference) ? GenerateGiftCardCode() : line.Reference;
                    if (await db.GiftCards.AnyAsync(g => g.Code == code, ct)) code = GenerateGiftCardCode();
                    var card = new GiftCard
                    {
                        Code = code, InitialValue = line.LineTotal, Balance = line.LineTotal, IssuedOn = now.Date,
                        ExpiresOn = now.Date.AddYears(1), PurchaserClientId = t.ClientId,
                        RecipientName = line.Description.Replace("Gift card for ", "")
                    };
                    card.Transactions.Add(new GiftCardTransaction { GiftCardId = card.Id, Amount = card.InitialValue, BalanceAfter = card.Balance, TicketId = t.Id, Date = now, Note = "Issued" });
                    db.GiftCards.Add(card);
                    line.Reference = code;
                    line.ItemId = card.Id;
                    break;
                }
                case TicketLineType.PackageSale when line.ItemId is { } packageId:
                {
                    var pkg = await db.Packages.AsNoTracking().Include(p => p.Items).ThenInclude(i => i.Service).FirstAsync(p => p.Id == packageId, ct);
                    for (var n = 0; n < (int)line.Quantity; n++)
                    {
                        var cp = new ClientPackage
                        {
                            ClientId = t.ClientId!.Value, PackageId = pkg.Id, Name = pkg.Name, PurchasedOn = now.Date,
                            ExpiresOn = now.Date.AddDays(pkg.ValidityDays), PricePaid = line.LineTotal / line.Quantity, TicketId = t.Id
                        };
                        foreach (var item in pkg.Items)
                            cp.Items.Add(new ClientPackageItem { ClientPackageId = cp.Id, ServiceId = item.ServiceId, ServiceName = item.Service?.Name ?? "", QuantityTotal = item.Quantity });
                        db.ClientPackages.Add(cp);
                    }
                    break;
                }
                case TicketLineType.MembershipSale when line.ItemId is { } planId:
                {
                    var plan = await db.MembershipPlans.AsNoTracking().FirstAsync(p => p.Id == planId, ct);
                    var current = await db.ClientMemberships.Where(m => m.ClientId == t.ClientId && m.Status == MembershipStatus.Active).ToListAsync(ct);
                    foreach (var m in current) { m.Status = MembershipStatus.Cancelled; m.EndDate = now.Date; }
                    db.ClientMemberships.Add(new ClientMembership
                    {
                        ClientId = t.ClientId!.Value, MembershipPlanId = plan.Id, StartDate = now.Date,
                        NextBillingDate = now.Date.AddMonths(plan.BillingIntervalMonths), CreditsRemaining = plan.IncludedQuantityPerPeriod
                    });
                    break;
                }
            }

            if (line.ClientPackageItemId is { } cpi)
            {
                var item = await db.ClientPackageItems.FirstOrDefaultAsync(i => i.Id == cpi, ct)
                           ?? throw new BusinessRuleException("Package no longer exists.");
                if (item.Remaining < line.Quantity) throw new BusinessRuleException($"Not enough {item.ServiceName} sessions left on the package.");
                item.QuantityUsed += (int)line.Quantity;
            }
        }

        // ── Loyalty & client stats ──
        var pointsEarned = 0;
        if (t.ClientId is { } clientId)
        {
            var client = await db.Clients.FirstAsync(c => c.Id == clientId, ct);
            if (S.LoyaltyEnabled)
            {
                var membership = await ActiveMembershipAsync(db, clientId, ct);
                var eligible = lines.Where(l => l.Type == TicketLineType.Service || S.LoyaltyEarnOnRetail && l.Type == TicketLineType.Product)
                    .Sum(l => l.NetExTax);
                eligible -= LoyaltyCalculator.RedemptionValue(t.LoyaltyPointsRedeemed, S.LoyaltyPointValue);
                pointsEarned = LoyaltyCalculator.PointsEarned(eligible, S.LoyaltyPointsPerCurrencyUnit, membership?.Plan?.LoyaltyMultiplier ?? 1m);
                if (pointsEarned > 0)
                {
                    client.LoyaltyPoints += pointsEarned;
                    t.LoyaltyPointsEarned = pointsEarned;
                    db.LoyaltyTransactions.Add(new LoyaltyTransaction
                    {
                        ClientId = clientId, Type = LoyaltyTransactionType.Earn, Points = pointsEarned, BalanceAfter = client.LoyaltyPoints,
                        TicketId = t.Id, Date = now, Note = $"Ticket {t.Number}"
                    });
                }
            }
            if (lines.Any(l => l.Type == TicketLineType.Service))
            {
                client.VisitCount++;
                client.FirstVisit ??= now;
                client.LastVisit = now;
            }
            client.LifetimeSpend += t.Total - t.TipTotal;
        }

        if (t.PromotionId is { } promoId)
        {
            var promo = await db.Promotions.FirstOrDefaultAsync(p => p.Id == promoId, ct);
            if (promo is not null) promo.TimesUsed++;
        }

        return pointsEarned;
    }

    // ───────────────────────────── Voids / refunds / fees ─────────────────────────────

    /// <summary>Voids a ticket and reverses stock, commissions, tips, loyalty, packages and gift cards.</summary>
    public async Task VoidAsync(Guid ticketId, string reason, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var t = await db.Tickets.Include(x => x.Lines).Include(x => x.Payments).FirstAsync(x => x.Id == ticketId, ct);
        var permission = t.Status == TicketStatus.Paid ? Permissions.CheckoutRefund : Permissions.CheckoutVoid;
        if (!_session.Has(permission)) throw new PermissionDeniedException(permission);
        if (t.Status is TicketStatus.Voided or TicketStatus.Refunded) return;
        if (string.IsNullOrWhiteSpace(reason)) throw new BusinessRuleException("Please give a reason.");

        var wasPaid = t.Status == TicketStatus.Paid;
        var now = _clock.Now;

        // Stock back in
        var movements = await db.StockMovements.Where(m => m.TicketId == t.Id).ToListAsync(ct);
        var products = await db.Products.Where(p => movements.Select(m => m.ProductId).Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        foreach (var m in movements.Where(m => m.Type is StockMovementType.Sale or StockMovementType.ServiceUsage))
            if (products.TryGetValue(m.ProductId, out var p))
                Move(db, p, StockMovementType.Return, -m.Quantity, t, $"Void {t.Number}: {reason}");

        foreach (var c in await db.CommissionEntries.Where(c => c.TicketId == t.Id).ToListAsync(ct)) c.IsDeleted = true;
        foreach (var a in await db.TipAllocations.Where(a => a.TicketId == t.Id).ToListAsync(ct)) a.IsDeleted = true;

        // Gift card redemptions restored, sold gift cards voided
        foreach (var tx in await db.GiftCardTransactions.Where(x => x.TicketId == t.Id).ToListAsync(ct))
        {
            var card = await db.GiftCards.FirstAsync(g => g.Id == tx.GiftCardId, ct);
            if (tx.Amount < 0)
            {
                card.Balance -= tx.Amount;
                card.Status = GiftCardStatus.Active;
                db.GiftCardTransactions.Add(new GiftCardTransaction { GiftCardId = card.Id, Amount = -tx.Amount, BalanceAfter = card.Balance, TicketId = t.Id, Date = now, Note = "Void" });
            }
            else
            {
                card.Status = GiftCardStatus.Void;
                card.Balance = 0;
            }
        }

        // Loyalty reversal
        if (t.ClientId is { } clientId)
        {
            var client = await db.Clients.FirstAsync(c => c.Id == clientId, ct);
            var delta = t.LoyaltyPointsRedeemed - t.LoyaltyPointsEarned;
            if (delta != 0)
            {
                client.LoyaltyPoints = Math.Max(0, client.LoyaltyPoints + delta);
                db.LoyaltyTransactions.Add(new LoyaltyTransaction { ClientId = clientId, Type = LoyaltyTransactionType.Adjust, Points = delta, BalanceAfter = client.LoyaltyPoints, TicketId = t.Id, Date = now, Note = $"Void {t.Number}" });
            }
            if (wasPaid)
            {
                client.LifetimeSpend -= t.Total - t.TipTotal;
                if (t.Lines.Any(l => l.Type == TicketLineType.Service)) client.VisitCount = Math.Max(0, client.VisitCount - 1);
            }
        }

        // Package sessions back, sold packages removed
        foreach (var line in t.Lines.Where(l => l.ClientPackageItemId != null))
        {
            var item = await db.ClientPackageItems.FirstOrDefaultAsync(i => i.Id == line.ClientPackageItemId, ct);
            if (item is not null && wasPaid) item.QuantityUsed = Math.Max(0, item.QuantityUsed - (int)line.Quantity);
        }
        foreach (var cp in await db.ClientPackages.Where(p => p.TicketId == t.Id).ToListAsync(ct)) cp.IsDeleted = true;

        // Refund tenders as negative payments so the cash-up balances.
        foreach (var p in t.Payments.Where(p => !p.IsVoided && p.Method != PaymentMethod.GiftCard && p.Method != PaymentMethod.LoyaltyPoints).ToList())
        {
            db.Payments.Add(new Payment
            {
                TicketId = t.Id, Method = p.Method, Amount = -p.Amount, Tendered = -p.Amount, Reference = $"Refund: {reason}",
                PaidAt = now, TakenById = _session.CurrentStaff?.Id ?? Guid.Empty
            });
        }

        t.Status = t.Payments.Any(p => !p.IsVoided && p.Amount > 0) ? TicketStatus.Refunded : TicketStatus.Voided;
        t.VoidReason = reason;
        t.ClosedAt = now;

        if (t.AppointmentId is { } apptId)
        {
            var appt = await db.Appointments.FirstOrDefaultAsync(a => a.Id == apptId, ct);
            if (appt is not null) { appt.TicketId = null; if (appt.Status == AppointmentStatus.Completed) appt.Status = AppointmentStatus.InService; }
        }

        _audit.Log(db, wasPaid ? "Ticket.Refunded" : "Ticket.Voided", nameof(Ticket), t.Id, $"{t.Number}: {reason}");
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Creates a ticket for a no-show fee, applying any deposit held.</summary>
    public async Task<Ticket> CreateNoShowFeeTicketAsync(Guid appointmentId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var appt = await db.Appointments.AsNoTracking().Include(a => a.Items).Include(a => a.Client)
            .FirstAsync(a => a.Id == appointmentId, ct);
        var fee = Money.Round(appt.TotalValue * S.NoShowFeePercent);
        var ticket = await NewTicketAsync(appt.ClientId, ct);
        ticket.AppointmentId = null;
        ticket.Notes = $"No-show fee for {appt.Start:g}";
        ticket.Lines.Add(new TicketLine
        {
            TicketId = ticket.Id, Type = TicketLineType.Fee, Description = "No-show fee", Category = "Fees",
            Quantity = 1, UnitPrice = Math.Max(fee, appt.DepositPaid), TaxRate = 0
        });
        if (appt.DepositPaid > 0)
            ticket.Payments.Add(new Payment { TicketId = ticket.Id, Method = PaymentMethod.Deposit, Amount = Math.Min(appt.DepositPaid, Math.Max(fee, appt.DepositPaid)), Tendered = appt.DepositPaid, Reference = "Forfeited deposit", PaidAt = _clock.Now, TakenById = _session.CurrentStaff?.Id ?? Guid.Empty });
        TicketCalculator.Recalculate(ticket);
        return ticket;
    }

    // ───────────────────────────── Helpers ─────────────────────────────

    private void Move(IAppDbContext db, Product product, StockMovementType type, decimal qty, Ticket t, string reason)
    {
        product.QuantityOnHand += qty;
        db.StockMovements.Add(new StockMovement
        {
            BranchId = t.BranchId, ProductId = product.Id, Type = type, Quantity = qty, UnitCost = product.CostPerBaseUnit,
            BalanceAfter = product.QuantityOnHand, Date = _clock.Now, Reference = t.Number, Reason = reason,
            TicketId = t.Id, StaffId = _session.CurrentStaff?.Id
        });
    }

    private void ApplyMembershipDiscount(TicketLine line, ClientMembership? membership)
    {
        var plan = membership?.Plan;
        if (plan is null) return;
        var pct = line.Type == TicketLineType.Service ? plan.ServiceDiscountPercent : plan.RetailDiscountPercent;
        if (pct <= 0) return;
        line.LineDiscountType = DiscountType.Percentage;
        line.LineDiscountValue = pct;
        line.DiscountReason = $"{plan.Name} member";
    }

    private async Task<ClientMembership?> ActiveMembershipAsync(IAppDbContext db, Guid clientId, CancellationToken ct)
    {
        var today = _clock.Today;
        var list = await db.ClientMemberships.AsNoTracking().Include(m => m.Plan)
            .Where(m => m.ClientId == clientId && m.Status == MembershipStatus.Active).ToListAsync(ct);
        return list.FirstOrDefault(m => m.IsActiveOn(today));
    }

    public DateTime CommissionPeriodStart(DateTime now) => S.CommissionPeriod switch
    {
        "Weekly" => now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7)),
        "Fortnightly" => now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7) - (ISOWeekNumber(now) % 2 == 0 ? 7 : 0)),
        _ => new DateTime(now.Year, now.Month, 1)
    };

    private static int ISOWeekNumber(DateTime d) => System.Globalization.ISOWeek.GetWeekOfYear(d);

    private async Task<string> NextTicketNumberAsync(IAppDbContext db, DateTime now, CancellationToken ct)
    {
        var prefix = now.ToString("yyMMdd") + "-";
        var today = now.Date;
        var count = await db.Tickets.CountAsync(t => t.OpenedAt >= today && t.OpenedAt < today.AddDays(1), ct);
        string number;
        do { number = prefix + (++count).ToString("000"); }
        while (await db.Tickets.AnyAsync(t => t.Number == number, ct));
        return number;
    }

    public static string GenerateGiftCardCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<char> chars = stackalloc char[8];
        for (var i = 0; i < chars.Length; i++) chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return $"GC-{new string(chars[..4])}-{new string(chars[4..])}";
    }

    private static void CopyScalars(Ticket from, Ticket to)
    {
        to.ClientId = from.ClientId;
        to.AppointmentId = from.AppointmentId;
        to.DiscountType = from.DiscountType;
        to.DiscountValue = from.DiscountValue;
        to.DiscountReason = from.DiscountReason;
        to.PromotionId = from.PromotionId;
        to.TipTotal = from.TipTotal;
        to.Notes = from.Notes;
        to.PricesIncludeTax = from.PricesIncludeTax;
    }

    private static TicketLine CloneLine(TicketLine l)
    {
        var id = Guid.NewGuid();
        return new TicketLine
        {
            Id = id, TicketId = l.TicketId, Type = l.Type, ItemId = l.ItemId, Description = l.Description, Category = l.Category,
            Reference = l.Reference, StaffId = l.StaffId, StaffName = l.StaffName, AssistantStaffId = l.AssistantStaffId,
            AssistantShare = l.AssistantShare, Quantity = l.Quantity, UnitPrice = l.UnitPrice, TaxRate = l.TaxRate,
            LineDiscountType = l.LineDiscountType, LineDiscountValue = l.LineDiscountValue, DiscountReason = l.DiscountReason,
            ClientPackageItemId = l.ClientPackageItemId, SortOrder = l.SortOrder,
            UsageOverrides = l.UsageOverrides.Select(u => new TicketLineUsage { TicketLineId = id, ProductId = u.ProductId, Quantity = u.Quantity }).ToList()
        };
    }
}
