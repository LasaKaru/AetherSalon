using System.Text.Json;
using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Settings;
using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

public sealed record TenderTotal(PaymentMethod Method, decimal Amount, int Count);

public sealed class DailyCloseSummary
{
    public DateTime Date { get; init; }
    public List<TenderTotal> Tenders { get; init; } = new();
    public decimal GrossSales { get; init; }
    public decimal Tax { get; init; }
    public decimal Discounts { get; init; }
    public decimal Tips { get; init; }
    public decimal CashSales { get; init; }
    public decimal CashExpenses { get; init; }
    public int TicketCount { get; init; }
    public int OpenTickets { get; init; }
    public decimal OpeningFloat { get; set; }
    public decimal ExpectedCash => OpeningFloat + CashSales - CashExpenses;
    public DailyClose? ExistingClose { get; init; }
}

public class DailyCloseService
{
    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IAuditLogger _audit;
    private readonly IClock _clock;
    private readonly ISettingsService _settings;

    public DailyCloseService(IAppDbContextFactory factory, ISessionContext session, IAuditLogger audit, IClock clock, ISettingsService settings)
    {
        _factory = factory;
        _session = session;
        _audit = audit;
        _clock = clock;
        _settings = settings;
    }

    public async Task<DailyCloseSummary> PrepareAsync(DateTime date, CancellationToken ct = default)
    {
        var day = date.Date;
        await using var db = _factory.Create();
        var payments = await db.Payments.AsNoTracking().Where(p => !p.IsVoided && p.PaidAt >= day && p.PaidAt < day.AddDays(1)).ToListAsync(ct);
        var tickets = await db.Tickets.AsNoTracking().Where(t => t.Status == TicketStatus.Paid && t.ClosedAt >= day && t.ClosedAt < day.AddDays(1)).ToListAsync(ct);
        var open = await db.Tickets.CountAsync(t => (t.Status == TicketStatus.Open || t.Status == TicketStatus.PartiallyPaid) && t.OpenedAt < day.AddDays(1), ct);
        var expenses = await db.Expenses.AsNoTracking().Where(e => !e.IsDeleted && e.Date >= day && e.Date < day.AddDays(1) && e.PaidWith == PaymentMethod.Cash).ToListAsync(ct);
        var existing = await db.DailyCloses.AsNoTracking().FirstOrDefaultAsync(d => d.BusinessDate == day && !d.IsDeleted, ct);

        return new DailyCloseSummary
        {
            Date = day,
            Tenders = payments.GroupBy(p => p.Method).Select(g => new TenderTotal(g.Key, g.Sum(p => p.Amount), g.Count())).OrderByDescending(t => t.Amount).ToList(),
            GrossSales = tickets.Sum(t => t.Total - t.TipTotal),
            Tax = tickets.Sum(t => t.TaxTotal),
            Discounts = tickets.Sum(t => t.DiscountTotal),
            Tips = tickets.Sum(t => t.TipTotal),
            CashSales = payments.Where(p => p.Method == PaymentMethod.Cash).Sum(p => p.Amount),
            CashExpenses = expenses.Sum(e => e.Amount),
            TicketCount = tickets.Count,
            OpenTickets = open,
            OpeningFloat = existing?.OpeningFloat ?? _settings.Current.DefaultOpeningFloat,
            ExistingClose = existing
        };
    }

    public static decimal CountDenominations(IReadOnlyDictionary<decimal, int> counts) =>
        Money.Round(counts.Sum(kv => kv.Key * kv.Value));

    public async Task<DailyClose> CloseAsync(DailyCloseSummary summary, IReadOnlyDictionary<decimal, int> denominations, decimal cashDrops, string notes, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.For(Permissions.Modules.CashUp, Permissions.Actions.Create)))
            throw new PermissionDeniedException("CashUp.Create");
        await using var db = _factory.Create();
        if (await db.DailyCloses.AnyAsync(d => d.BusinessDate == summary.Date && !d.IsDeleted, ct))
            throw new BusinessRuleException("This day has already been closed.");

        var counted = CountDenominations(denominations);
        var expected = summary.ExpectedCash - cashDrops;
        var close = new DailyClose
        {
            BranchId = _session.BranchId,
            BusinessDate = summary.Date,
            OpeningFloat = summary.OpeningFloat,
            CashSales = summary.CashSales,
            CashExpenses = summary.CashExpenses,
            CashDrops = cashDrops,
            ExpectedCash = expected,
            CountedCash = counted,
            Variance = Money.Round(counted - expected),
            CardTotal = summary.Tenders.Where(t => t.Method == PaymentMethod.Card).Sum(t => t.Amount),
            WalletTotal = summary.Tenders.Where(t => t.Method == PaymentMethod.MobileWallet).Sum(t => t.Amount),
            OtherTotal = summary.Tenders.Where(t => t.Method is not (PaymentMethod.Cash or PaymentMethod.Card or PaymentMethod.MobileWallet)).Sum(t => t.Amount),
            GrossSales = summary.GrossSales,
            TipsTotal = summary.Tips,
            TicketCount = summary.TicketCount,
            DenominationsJson = JsonSerializer.Serialize(denominations.ToDictionary(k => k.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), v => v.Value)),
            Notes = notes,
            ClosedById = _session.CurrentStaff?.Id ?? Guid.Empty,
            ClosedAtUtc = _clock.UtcNow
        };
        db.DailyCloses.Add(close);
        _audit.Log(db, "Day.Closed", nameof(DailyClose), close.Id, $"{summary.Date:d} variance {close.Variance:0.00}");
        await db.SaveChangesAsync(ct);
        return close;
    }

    public async Task<List<DailyClose>> HistoryAsync(int take = 60, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.DailyCloses.AsNoTracking().Where(d => !d.IsDeleted).OrderByDescending(d => d.BusinessDate).Take(take).ToListAsync(ct);
    }

    // ── Expenses ──

    public async Task<List<Expense>> GetExpensesAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Expenses.AsNoTracking().Where(e => !e.IsDeleted && e.Date >= from && e.Date < to).OrderByDescending(e => e.Date).ToListAsync(ct);
    }

    public async Task<Expense> SaveExpenseAsync(Expense expense, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.For(Permissions.Modules.Expenses, Permissions.Actions.Create)))
            throw new PermissionDeniedException("Expenses.Create");
        if (expense.Amount <= 0) throw new BusinessRuleException("Amount must be positive.");
        await using var db = _factory.Create();
        var existing = await db.Expenses.FirstOrDefaultAsync(e => e.Id == expense.Id, ct);
        if (existing is null)
        {
            expense.BranchId = _session.BranchId;
            expense.StaffId ??= _session.CurrentStaff?.Id;
            db.Expenses.Add(expense);
        }
        else
        {
            existing.Date = expense.Date;
            existing.Category = expense.Category;
            existing.Description = expense.Description;
            existing.Amount = expense.Amount;
            existing.PaidWith = expense.PaidWith;
            existing.Reference = expense.Reference;
        }
        _audit.Log(db, "Expense.Saved", nameof(Expense), expense.Id, $"{expense.Category} {expense.Amount:0.00}");
        await db.SaveChangesAsync(ct);
        return existing ?? expense;
    }

    public async Task DeleteExpenseAsync(Guid id, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.For(Permissions.Modules.Expenses, Permissions.Actions.Delete)))
            throw new PermissionDeniedException("Expenses.Delete");
        await using var db = _factory.Create();
        var e = await db.Expenses.FirstAsync(x => x.Id == id, ct);
        e.IsDeleted = true;
        await db.SaveChangesAsync(ct);
    }
}
