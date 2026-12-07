using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Calculations;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

public sealed record WaitlistRow(WaitlistEntry Entry, int Position, DateTime EstimatedStart, TimeSpan EstimatedWait, Guid? LikelyStaffId, string LikelyStaffName);

public class WaitlistService
{
    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IClock _clock;
    private readonly AppointmentService _appointments;
    private readonly NotificationService _notifications;

    public WaitlistService(IAppDbContextFactory factory, ISessionContext session, IClock clock, AppointmentService appointments, NotificationService notifications)
    {
        _factory = factory;
        _session = session;
        _clock = clock;
        _appointments = appointments;
        _notifications = notifications;
    }

    public async Task<List<WaitlistRow>> GetTodayAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var today = _clock.Today;
        var entries = await db.Waitlist.AsNoTracking()
            .Where(w => !w.IsDeleted && w.Status == WaitlistStatus.Waiting && (w.RequestedDate == null || w.RequestedDate == today) && w.AddedAt >= today.AddDays(-1))
            .Include(w => w.Client).Include(w => w.Service)
            .ToListAsync(ct);
        if (entries.Count == 0) return new();

        var staff = await db.Staff.AsNoTracking().Where(s => s.IsActive && s.IsBookable).Include(s => s.ServiceOverrides).Include(s => s.WorkingHours).ToListAsync(ct);
        var working = staff.Where(s => s.WorkingHours.Count == 0 || s.WorkingHours.Any(h => h.Day == today.DayOfWeek && h.IsWorking)).ToList();
        var appts = await db.Appointments.AsNoTracking()
            .Where(a => !a.IsDeleted && a.Start < today.AddDays(1) && a.End > today).Include(a => a.Items).ToListAsync(ct);
        var branch = await db.Branches.AsNoTracking().FirstOrDefaultAsync(ct);
        var closing = today + (branch?.ClosesAt ?? TimeSpan.FromHours(19));

        var busy = ScheduleConflictDetector.BusyMap(appts);
        var estimates = WaitTimeEstimator.Estimate(
            _clock.Now, entries, busy, working.Select(s => s.Id).ToList(),
            e => e.Service?.DurationMinutes ?? 30,
            (e, staffId) => e.ServiceId is null || working.First(s => s.Id == staffId).ServiceOverrides
                .All(o => o.ServiceId != e.ServiceId || o.CanPerform),
            closing);

        var names = staff.ToDictionary(s => s.Id, s => s.FullName);
        return estimates.Select((e, i) =>
        {
            var entry = entries.First(x => x.Id == e.EntryId);
            return new WaitlistRow(entry, i + 1, e.EstimatedStart, e.Wait < TimeSpan.Zero ? TimeSpan.Zero : e.Wait, e.StaffId,
                e.StaffId is { } sid && names.TryGetValue(sid, out var n) ? n : "Next available");
        }).ToList();
    }

    public async Task<WaitlistEntry> AddAsync(WaitlistEntry entry, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        entry.BranchId = _session.BranchId;
        entry.AddedAt = _clock.Now;
        entry.Client = null;
        entry.Service = null;
        db.Waitlist.Add(entry);
        await db.SaveChangesAsync(ct);
        return entry;
    }

    public async Task SetStatusAsync(Guid entryId, WaitlistStatus status, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var e = await db.Waitlist.FirstAsync(w => w.Id == entryId, ct);
        e.Status = status;
        if (status == WaitlistStatus.Notified) e.NotifiedAt = _clock.Now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Texts the client that their chair is nearly ready.</summary>
    public async Task NotifyAsync(Guid entryId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var e = await db.Waitlist.Include(w => w.Client).FirstAsync(w => w.Id == entryId, ct);
        var phone = e.Client?.Phone ?? e.Phone;
        if (!string.IsNullOrWhiteSpace(phone))
            await _notifications.SendAsync(MessageChannel.Sms, phone, "", $"Hi {e.DisplayName}, your chair is almost ready – please head back to the salon!", e.ClientId, null, "Waitlist", ct);
        e.Status = WaitlistStatus.Notified;
        e.NotifiedAt = _clock.Now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Turns a waiting client into a checked-in walk-in appointment.</summary>
    public async Task<SaveAppointmentResult> SeatAsync(Guid entryId, Guid? staffId, CancellationToken ct = default)
    {
        WaitlistEntry entry;
        await using (var db = _factory.Create())
        {
            entry = await db.Waitlist.AsNoTracking().FirstAsync(w => w.Id == entryId, ct);
        }
        var serviceId = entry.ServiceId ?? throw new BusinessRuleException("Pick a service for this guest first.");
        var result = await _appointments.CreateWalkInAsync(entry.ClientId, entry.Name, serviceId, staffId ?? entry.PreferredStaffId, ct);
        if (result.Saved)
        {
            await using var db = _factory.Create();
            var e = await db.Waitlist.FirstAsync(w => w.Id == entryId, ct);
            e.Status = WaitlistStatus.Seated;
            e.AppointmentId = result.Appointment?.Id;
            await db.SaveChangesAsync(ct);
        }
        return result;
    }
}
