using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Calculations;
using AetherSalon.Application.Settings;
using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

public sealed record StaffPerformance(
    Guid StaffId, string Name, string Color,
    decimal ServiceSales, decimal RetailSales, int ServicesCount, int ClientsServed,
    decimal Commission, decimal Tips, decimal AverageTicket, double UtilizationPercent,
    double RebookRatePercent, double RetailAttachPercent, double HoursWorked);

public class StaffService
{
    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IAuditLogger _audit;
    private readonly IClock _clock;
    private readonly IPinHasher _hasher;
    private readonly ISettingsService _settings;

    public StaffService(IAppDbContextFactory factory, ISessionContext session, IAuditLogger audit, IClock clock, IPinHasher hasher, ISettingsService settings)
    {
        _factory = factory;
        _session = session;
        _audit = audit;
        _clock = clock;
        _hasher = hasher;
        _settings = settings;
    }

    public async Task<List<Staff>> ListAsync(bool includeInactive = false, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Staff.AsNoTracking().Include(s => s.Role).Include(s => s.CommissionPlan).Include(s => s.WorkingHours)
            .Where(s => !s.IsDeleted && (includeInactive || s.IsActive))
            .OrderBy(s => s.SortOrder).ThenBy(s => s.FirstName).ToListAsync(ct);
    }

    public async Task<List<Role>> GetRolesAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Roles.AsNoTracking().Where(r => !r.IsDeleted).OrderBy(r => r.Name).ToListAsync(ct);
    }

    public async Task SaveRoleAsync(Role role, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.SettingsRoles)) throw new PermissionDeniedException(Permissions.SettingsRoles);
        await using var db = _factory.Create();
        var existing = await db.Roles.FirstOrDefaultAsync(r => r.Id == role.Id, ct);
        if (existing is null) db.Roles.Add(role);
        else
        {
            if (existing.IsSystem && role.Permissions.Count < Permissions.All.Count) role.Permissions = Permissions.All.ToList();
            existing.Name = role.Name;
            existing.Description = role.Description;
            existing.DashboardKind = role.DashboardKind;
            existing.Permissions = role.Permissions.Distinct().ToList();
        }
        _audit.Log(db, "Role.Saved", nameof(Role), role.Id, $"{role.Name}: {role.Permissions.Count} permissions");
        await db.SaveChangesAsync(ct);
    }

    public async Task<Staff> SaveAsync(Staff staff, string? newPin, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var existing = await db.Staff.Include(s => s.WorkingHours).FirstOrDefaultAsync(s => s.Id == staff.Id, ct);
        var action = existing is null ? Permissions.Actions.Create : Permissions.Actions.Edit;
        if (!_session.Has(Permissions.For(Permissions.Modules.Staff, action))) throw new PermissionDeniedException($"Staff.{action}");

        if (!string.IsNullOrWhiteSpace(newPin))
        {
            if (newPin.Length is < 4 or > 8 || !newPin.All(char.IsDigit)) throw new BusinessRuleException("PIN must be 4–8 digits.");
            (staff.PinHash, staff.PinSalt) = _hasher.Hash(newPin);
        }

        if (existing is null)
        {
            if (string.IsNullOrEmpty(staff.PinHash)) throw new BusinessRuleException("Set a PIN for the new team member.");
            staff.Role = null;
            staff.CommissionPlan = null;
            if (staff.WorkingHours.Count == 0)
                foreach (var day in Enum.GetValues<DayOfWeek>())
                    staff.WorkingHours.Add(new StaffWorkingHours { StaffId = staff.Id, Day = day, IsWorking = day != DayOfWeek.Sunday });
            db.Staff.Add(staff);
        }
        else
        {
            existing.FirstName = staff.FirstName;
            existing.LastName = staff.LastName;
            existing.DisplayName = staff.DisplayName;
            existing.Title = staff.Title;
            existing.Phone = staff.Phone;
            existing.Email = staff.Email;
            existing.Color = staff.Color;
            existing.PhotoPath = staff.PhotoPath;
            existing.RoleId = staff.RoleId;
            existing.IsBookable = staff.IsBookable;
            existing.IsActive = staff.IsActive;
            existing.SortOrder = staff.SortOrder;
            existing.HourlyRate = staff.HourlyRate;
            existing.CommissionPlanId = staff.CommissionPlanId;
            existing.BiometricEnabled = staff.BiometricEnabled;
            if (!string.IsNullOrWhiteSpace(newPin)) { existing.PinHash = staff.PinHash; existing.PinSalt = staff.PinSalt; }
            foreach (var h in staff.WorkingHours)
            {
                var row = existing.WorkingHours.FirstOrDefault(x => x.Day == h.Day);
                if (row is null) db.StaffWorkingHours.Add(new StaffWorkingHours { StaffId = existing.Id, Day = h.Day, Start = h.Start, End = h.End, IsWorking = h.IsWorking });
                else { row.Start = h.Start; row.End = h.End; row.IsWorking = h.IsWorking; }
            }
        }
        _audit.Log(db, existing is null ? "Staff.Created" : "Staff.Updated", nameof(Staff), staff.Id, staff.FullName);
        await db.SaveChangesAsync(ct);
        return existing ?? staff;
    }

    // ── Commission plans ──

    public async Task<List<CommissionPlan>> GetPlansAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.CommissionPlans.AsNoTracking().Include(p => p.Rules).Include(p => p.Tiers)
            .Where(p => !p.IsDeleted).OrderBy(p => p.Name).AsSplitQuery().ToListAsync(ct);
    }

    public async Task SavePlanAsync(CommissionPlan plan, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.StaffViewPay)) throw new PermissionDeniedException(Permissions.StaffViewPay);
        await using var db = _factory.Create();
        var existing = await db.CommissionPlans.Include(p => p.Rules).Include(p => p.Tiers).FirstOrDefaultAsync(p => p.Id == plan.Id, ct);
        if (existing is null)
        {
            foreach (var r in plan.Rules) r.CommissionPlanId = plan.Id;
            foreach (var t in plan.Tiers) t.CommissionPlanId = plan.Id;
            db.CommissionPlans.Add(plan);
        }
        else
        {
            existing.Name = plan.Name;
            existing.DefaultServiceRate = plan.DefaultServiceRate;
            existing.DefaultRetailRate = plan.DefaultRetailRate;
            existing.TierMode = plan.TierMode;
            existing.DeductBackbarCost = plan.DeductBackbarCost;
            existing.PayOnPackageRedemptions = plan.PayOnPackageRedemptions;
            db.CommissionRules.RemoveRange(existing.Rules);
            db.CommissionTiers.RemoveRange(existing.Tiers);
            foreach (var r in plan.Rules)
                db.CommissionRules.Add(new CommissionRule { CommissionPlanId = existing.Id, Scope = r.Scope, TargetId = r.TargetId, TargetText = r.TargetText, ValueType = r.ValueType, Value = r.Value });
            foreach (var t in plan.Tiers)
                db.CommissionTiers.Add(new CommissionTier { CommissionPlanId = existing.Id, AppliesTo = t.AppliesTo, Threshold = t.Threshold, Rate = t.Rate });
        }
        _audit.Log(db, "CommissionPlan.Saved", nameof(CommissionPlan), plan.Id, plan.Name);
        await db.SaveChangesAsync(ct);
    }

    // ── Time clock ──

    public async Task<TimeClockEntry?> GetOpenShiftAsync(Guid staffId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.TimeClock.AsNoTracking().Where(t => t.StaffId == staffId && t.ClockOutUtc == null)
            .OrderByDescending(t => t.ClockInUtc).FirstOrDefaultAsync(ct);
    }

    public async Task<TimeClockEntry> ToggleClockAsync(Guid staffId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var open = await db.TimeClock.Where(t => t.StaffId == staffId && t.ClockOutUtc == null).OrderByDescending(t => t.ClockInUtc).FirstOrDefaultAsync(ct);
        if (open is not null)
        {
            open.ClockOutUtc = _clock.UtcNow;
            _audit.Log(db, "Clock.Out", nameof(Staff), staffId);
        }
        else
        {
            open = new TimeClockEntry { BranchId = _session.BranchId, StaffId = staffId, ClockInUtc = _clock.UtcNow };
            db.TimeClock.Add(open);
            _audit.Log(db, "Clock.In", nameof(Staff), staffId);
        }
        await db.SaveChangesAsync(ct);
        return open;
    }

    public async Task<List<TimeClockEntry>> GetTimesheetAsync(Guid? staffId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        return await db.TimeClock.AsNoTracking().Where(t => (staffId == null || t.StaffId == staffId) && t.ClockInUtc >= fromUtc && t.ClockInUtc < toUtc)
            .OrderByDescending(t => t.ClockInUtc).ToListAsync(ct);
    }

    // ── Payouts ──

    /// <summary>Calculates (without saving) what a staff member is owed for a period.</summary>
    public async Task<Payout> PreviewPayoutAsync(Guid staffId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var staff = await db.Staff.AsNoTracking().Include(s => s.CommissionPlan!).ThenInclude(p => p.Tiers).FirstAsync(s => s.Id == staffId, ct);
        var entries = await db.CommissionEntries.AsNoTracking()
            .Where(c => c.StaffId == staffId && !c.IsDeleted && c.PayoutId == null && c.Date >= from && c.Date < to).ToListAsync(ct);
        var tips = await db.TipAllocations.AsNoTracking()
            .Where(t => t.StaffId == staffId && !t.IsDeleted && t.PayoutId == null && t.Date >= from && t.Date < to).ToListAsync(ct);
        var shifts = await db.TimeClock.AsNoTracking()
            .Where(t => t.StaffId == staffId && t.ClockInUtc >= from.ToUniversalTime() && t.ClockInUtc < to.ToUniversalTime()).ToListAsync(ct);

        // Pool tips: share the pool equally between staff who were clocked in that day.
        var poolTips = await db.TipAllocations.AsNoTracking().Where(t => t.StaffId == null && !t.IsDeleted && t.Date >= from && t.Date < to).ToListAsync(ct);
        var allShifts = await db.TimeClock.AsNoTracking().Where(t => t.ClockInUtc >= from.ToUniversalTime() && t.ClockInUtc < to.ToUniversalTime()).ToListAsync(ct);
        decimal poolShare = 0;
        foreach (var day in poolTips.GroupBy(p => p.Date.Date))
        {
            var onShift = allShifts.Where(s => s.ClockInUtc.ToLocalTime().Date == day.Key).Select(s => s.StaffId).Distinct().ToList();
            if (onShift.Contains(staffId)) poolShare += Money.Round(day.Sum(p => p.Amount) / onShift.Count);
        }

        var service = entries.Where(e => e.LineType == TicketLineType.Service).Sum(e => e.Amount);
        var retail = entries.Where(e => e.LineType == TicketLineType.Product).Sum(e => e.Amount);

        decimal trueUp = 0;
        if (staff.CommissionPlan is { TierMode: TierMode.Sliding } plan)
        {
            foreach (var appliesTo in new[] { TierAppliesTo.Services, TierAppliesTo.Retail })
            {
                var type = appliesTo == TierAppliesTo.Services ? TicketLineType.Service : TicketLineType.Product;
                var tiers = plan.Tiers.Where(t => t.AppliesTo == appliesTo).OrderBy(t => t.Threshold).ToList();
                if (tiers.Count == 0) continue;
                var typed = entries.Where(e => e.LineType == type && e.Description.Contains("Tiered")).ToList();
                trueUp += CommissionCalculator.SlidingTrueUp(tiers, typed.Sum(e => e.Basis), typed.Sum(e => e.Amount));
            }
        }

        var hours = shifts.Sum(s => s.HoursWorked);
        var hourly = Money.Round((decimal)hours * staff.HourlyRate);
        var tipTotal = tips.Sum(t => t.Amount);
        return new Payout
        {
            BranchId = _session.BranchId, StaffId = staffId, PeriodStart = from, PeriodEnd = to,
            ServiceCommission = service, RetailCommission = retail, TierTrueUp = trueUp, Tips = tipTotal, PoolTips = poolShare,
            HoursWorked = Math.Round(hours, 2), HourlyPay = hourly,
            Total = Money.Round(service + retail + trueUp + tipTotal + poolShare + hourly)
        };
    }

    public async Task<Payout> FinalizePayoutAsync(Payout preview, decimal adjustments, string notes, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.StaffViewPay)) throw new PermissionDeniedException(Permissions.StaffViewPay);
        await using var db = _factory.Create();
        preview.Adjustments = adjustments;
        preview.Notes = notes;
        preview.Total = Money.Round(preview.ServiceCommission + preview.RetailCommission + preview.TierTrueUp + preview.Tips + preview.PoolTips + preview.HourlyPay + adjustments);
        preview.PaidAtUtc = _clock.UtcNow;
        db.Payouts.Add(preview);

        var entries = await db.CommissionEntries.Where(c => c.StaffId == preview.StaffId && !c.IsDeleted && c.PayoutId == null && c.Date >= preview.PeriodStart && c.Date < preview.PeriodEnd).ToListAsync(ct);
        foreach (var e in entries) e.PayoutId = preview.Id;
        var tips = await db.TipAllocations.Where(t => t.StaffId == preview.StaffId && !t.IsDeleted && t.PayoutId == null && t.Date >= preview.PeriodStart && t.Date < preview.PeriodEnd).ToListAsync(ct);
        foreach (var t in tips) t.PayoutId = preview.Id;

        _audit.Log(db, "Payout.Paid", nameof(Payout), preview.Id, $"{_settings.Current.FormatMoney(preview.Total)}");
        await db.SaveChangesAsync(ct);
        return preview;
    }

    public async Task<List<Payout>> GetPayoutHistoryAsync(Guid? staffId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Payouts.AsNoTracking().Where(p => staffId == null || p.StaffId == staffId)
            .OrderByDescending(p => p.PeriodEnd).Take(100).ToListAsync(ct);
    }

    // ── Performance ──

    public async Task<List<StaffPerformance>> GetPerformanceAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var staff = await db.Staff.AsNoTracking().Include(s => s.WorkingHours).Where(s => !s.IsDeleted && s.IsActive).ToListAsync(ct);
        var tickets = await db.Tickets.AsNoTracking().Include(t => t.Lines)
            .Where(t => t.Status == TicketStatus.Paid && t.ClosedAt >= from && t.ClosedAt < to).ToListAsync(ct);
        var commissions = await db.CommissionEntries.AsNoTracking().Where(c => !c.IsDeleted && c.Date >= from && c.Date < to).ToListAsync(ct);
        var tips = await db.TipAllocations.AsNoTracking().Where(t => !t.IsDeleted && t.StaffId != null && t.Date >= from && t.Date < to).ToListAsync(ct);
        var appts = await db.Appointments.AsNoTracking().Include(a => a.Items)
            .Where(a => !a.IsDeleted && a.Start >= from && a.Start < to && a.Status != AppointmentStatus.Cancelled).ToListAsync(ct);
        var futureAppts = await db.Appointments.AsNoTracking().Where(a => !a.IsDeleted && a.Start >= from && a.ClientId != null)
            .Select(a => new { a.ClientId, a.CreatedAtUtc, a.Start }).ToListAsync(ct);
        var shifts = await db.TimeClock.AsNoTracking().Where(t => t.ClockInUtc >= from.ToUniversalTime() && t.ClockInUtc < to.ToUniversalTime()).ToListAsync(ct);

        var result = new List<StaffPerformance>();
        foreach (var s in staff)
        {
            var lines = tickets.SelectMany(t => t.Lines.Select(l => (t, l))).Where(x => x.l.StaffId == s.Id).ToList();
            var serviceSales = lines.Where(x => x.l.Type == TicketLineType.Service).Sum(x => x.l.NetExTax);
            var retailSales = lines.Where(x => x.l.Type == TicketLineType.Product).Sum(x => x.l.NetExTax);
            var serviceTickets = lines.Where(x => x.l.Type == TicketLineType.Service).Select(x => x.t).Distinct().ToList();
            var clients = serviceTickets.Where(t => t.ClientId != null).Select(t => t.ClientId!.Value).Distinct().ToList();

            var bookedMinutes = appts.SelectMany(a => a.Items).Where(i => i.StaffId == s.Id).Sum(i => i.DurationMinutes);
            var availableMinutes = 0.0;
            for (var d = from.Date; d < to.Date; d = d.AddDays(1))
            {
                var h = s.WorkingHours.FirstOrDefault(w => w.Day == d.DayOfWeek);
                if (h is { IsWorking: true }) availableMinutes += (h.End - h.Start).TotalMinutes;
                else if (s.WorkingHours.Count == 0) availableMinutes += 8 * 60;
            }

            // Rebooked = client had another appointment created within 1 day of the service ticket.
            var rebooked = serviceTickets.Count(t => t.ClientId != null && futureAppts.Any(a => a.ClientId == t.ClientId
                && a.Start > (t.ClosedAt ?? t.OpenedAt).AddDays(1) && Math.Abs((a.CreatedAtUtc.ToLocalTime() - (t.ClosedAt ?? t.OpenedAt)).TotalHours) < 24));
            var withRetail = serviceTickets.Count(t => t.Lines.Any(l => l.Type == TicketLineType.Product));

            result.Add(new StaffPerformance(
                s.Id, s.FullName, s.Color, serviceSales, retailSales,
                lines.Count(x => x.l.Type == TicketLineType.Service), clients.Count,
                commissions.Where(c => c.StaffId == s.Id).Sum(c => c.Amount),
                tips.Where(t => t.StaffId == s.Id).Sum(t => t.Amount),
                serviceTickets.Count == 0 ? 0 : Math.Round((serviceSales + retailSales) / serviceTickets.Count, 2),
                availableMinutes <= 0 ? 0 : Math.Round(Math.Min(100, bookedMinutes / availableMinutes * 100), 1),
                serviceTickets.Count == 0 ? 0 : Math.Round(rebooked * 100.0 / serviceTickets.Count, 1),
                serviceTickets.Count == 0 ? 0 : Math.Round(withRetail * 100.0 / serviceTickets.Count, 1),
                Math.Round(shifts.Where(x => x.StaffId == s.Id).Sum(x => x.HoursWorked), 1)));
        }
        return result.OrderByDescending(r => r.ServiceSales + r.RetailSales).ToList();
    }
}
