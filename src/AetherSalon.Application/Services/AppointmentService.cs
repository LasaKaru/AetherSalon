using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Calculations;
using AetherSalon.Application.Settings;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

public sealed class AppointmentItemDraft
{
    public Guid ServiceId { get; set; }
    public Guid StaffId { get; set; }
    /// <summary>Null = start right after the previous item.</summary>
    public DateTime? Start { get; set; }
    public int? DurationMinutes { get; set; }
    public decimal? Price { get; set; }
}

public sealed class AppointmentDraft
{
    public Guid? Id { get; set; }
    public Guid? ClientId { get; set; }
    public string GuestName { get; set; } = "";
    public string GuestPhone { get; set; } = "";
    public DateTime Start { get; set; }
    public AppointmentSource Source { get; set; } = AppointmentSource.Phone;
    public AppointmentStatus Status { get; set; } = AppointmentStatus.Booked;
    public string Notes { get; set; } = "";
    public decimal DepositAmount { get; set; }
    public decimal DepositPaid { get; set; }
    public PaymentMethod? DepositMethod { get; set; }
    public List<AppointmentItemDraft> Items { get; set; } = new();
    /// <summary>Repeat every N weeks (0 = no repeat).</summary>
    public int RepeatEveryWeeks { get; set; }
    public int RepeatOccurrences { get; set; }
    /// <summary>Save even if there are double-booking warnings.</summary>
    public bool OverrideWarnings { get; set; }
    public bool SendConfirmation { get; set; } = true;
}

public sealed record SaveAppointmentResult(bool Saved, Appointment? Appointment, IReadOnlyList<ScheduleConflict> Warnings, int CreatedOccurrences = 1);

public sealed record AvailableSlot(Guid StaffId, string StaffName, DateTime Start);

public class AppointmentService
{
    private static readonly Dictionary<AppointmentStatus, AppointmentStatus[]> Transitions = new()
    {
        [AppointmentStatus.Booked] = new[] { AppointmentStatus.Confirmed, AppointmentStatus.CheckedIn, AppointmentStatus.InService, AppointmentStatus.Cancelled, AppointmentStatus.NoShow },
        [AppointmentStatus.Confirmed] = new[] { AppointmentStatus.Booked, AppointmentStatus.CheckedIn, AppointmentStatus.InService, AppointmentStatus.Cancelled, AppointmentStatus.NoShow },
        [AppointmentStatus.CheckedIn] = new[] { AppointmentStatus.Confirmed, AppointmentStatus.InService, AppointmentStatus.Completed, AppointmentStatus.Cancelled },
        [AppointmentStatus.InService] = new[] { AppointmentStatus.CheckedIn, AppointmentStatus.Completed },
        [AppointmentStatus.Completed] = new[] { AppointmentStatus.InService },
        [AppointmentStatus.NoShow] = new[] { AppointmentStatus.Booked },
        [AppointmentStatus.Cancelled] = new[] { AppointmentStatus.Booked },
    };

    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IAuditLogger _audit;
    private readonly IClock _clock;
    private readonly ISettingsService _settings;

    public AppointmentService(IAppDbContextFactory factory, ISessionContext session, IAuditLogger audit, IClock clock, ISettingsService settings)
    {
        _factory = factory;
        _session = session;
        _audit = audit;
        _clock = clock;
        _settings = settings;
    }

    public static bool CanTransition(AppointmentStatus from, AppointmentStatus to) =>
        from == to || Transitions.TryGetValue(from, out var allowed) && allowed.Contains(to);

    public static IReadOnlyList<AppointmentStatus> NextStatuses(AppointmentStatus from) =>
        Transitions.TryGetValue(from, out var allowed) ? allowed : Array.Empty<AppointmentStatus>();

    public async Task<List<Staff>> GetBookableStaffAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Staff.AsNoTracking()
            .Where(s => s.IsActive && s.IsBookable && !s.IsDeleted)
            .Include(s => s.WorkingHours).Include(s => s.ServiceOverrides)
            .OrderBy(s => s.SortOrder).ThenBy(s => s.FirstName)
            .ToListAsync(ct);
    }

    public async Task<List<Appointment>> GetRangeAsync(DateTime from, DateTime to, Guid? staffId = null, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var query = db.Appointments.AsNoTracking()
            .Where(a => !a.IsDeleted && a.Start < to && a.End > from)
            .Include(a => a.Client)
            .Include(a => a.Items).ThenInclude(i => i.Service)
            .Include(a => a.Items).ThenInclude(i => i.Staff)
            .AsSplitQuery();
        if (staffId is not null) query = query.Where(a => a.Items.Any(i => i.StaffId == staffId));
        var list = await query.ToListAsync(ct);
        return list.OrderBy(a => a.Start).ToList();
    }

    public Task<List<Appointment>> GetDayAsync(DateTime day, CancellationToken ct = default) =>
        GetRangeAsync(day.Date, day.Date.AddDays(1), null, ct);

    public async Task<Appointment?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Appointments.AsNoTracking()
            .Include(a => a.Client)
            .Include(a => a.Items).ThenInclude(i => i.Service)
            .Include(a => a.Items).ThenInclude(i => i.Staff)
            .AsSplitQuery()
            .FirstOrDefaultAsync(a => a.Id == id, ct);
    }

    /// <summary>Builds (but does not save) an appointment from a draft, applying staff-specific prices/durations.</summary>
    public async Task<Appointment> BuildAsync(IAppDbContext db, AppointmentDraft draft, CancellationToken ct)
    {
        var serviceIds = draft.Items.Select(i => i.ServiceId).Distinct().ToList();
        var staffIds = draft.Items.Select(i => i.StaffId).Distinct().ToList();
        var services = await db.Services.AsNoTracking().Where(s => serviceIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var staff = await db.Staff.AsNoTracking().Where(s => staffIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var overrides = await db.StaffServiceOverrides.AsNoTracking()
            .Where(o => staffIds.Contains(o.StaffId) && serviceIds.Contains(o.ServiceId)).ToListAsync(ct);

        var appt = new Appointment
        {
            BranchId = _session.BranchId,
            ClientId = draft.ClientId,
            GuestName = draft.GuestName,
            GuestPhone = draft.GuestPhone,
            Source = draft.Source,
            Status = draft.Status,
            Notes = draft.Notes,
            DepositAmount = draft.DepositAmount,
            DepositPaid = draft.DepositPaid,
            DepositMethod = draft.DepositMethod,
            BookedById = _session.CurrentStaff?.Id,
            Start = draft.Start
        };
        if (draft.Id is { } id) appt.Id = id;

        var cursor = draft.Start;
        var order = 0;
        foreach (var d in draft.Items)
        {
            if (!services.TryGetValue(d.ServiceId, out var svc)) throw new BusinessRuleException("Unknown service.");
            var ov = overrides.FirstOrDefault(o => o.StaffId == d.StaffId && o.ServiceId == d.ServiceId);
            var duration = d.DurationMinutes ?? ov?.DurationMinutes ?? svc.DurationMinutes;
            var start = d.Start ?? cursor;
            appt.Items.Add(new AppointmentItem
            {
                AppointmentId = appt.Id,
                ServiceId = svc.Id,
                Service = svc,
                StaffId = d.StaffId,
                Staff = staff.GetValueOrDefault(d.StaffId),
                Start = start,
                DurationMinutes = duration,
                ProcessingOffsetMinutes = svc.ProcessingOffsetMinutes,
                ProcessingMinutes = svc.ProcessingMinutes,
                Price = d.Price ?? ov?.Price ?? svc.Price,
                SortOrder = order++
            });
            // The next service starts when this one ends, unless it can happen during processing.
            cursor = start.AddMinutes(duration + svc.BufferMinutes);
        }
        appt.RecalculateSpan();
        if (appt.Items.Count == 0) appt.End = appt.Start.AddMinutes(30);
        if (appt.DepositAmount == 0)
            appt.DepositAmount = appt.Items.Where(i => i.Service?.RequiresDeposit == true).Sum(i => i.Service!.DepositAmount);
        return appt;
    }

    public async Task<IReadOnlyList<ScheduleConflict>> CheckConflictsAsync(IAppDbContext db, Appointment candidate, CancellationToken ct)
    {
        var staffIds = candidate.Items.Select(i => i.StaffId).Distinct().ToList();
        var from = candidate.Start.Date;
        var to = from.AddDays(1);
        var existing = await db.Appointments.AsNoTracking()
            .Where(a => !a.IsDeleted && a.Id != candidate.Id && a.Start < to && a.End > from
                        && (a.Items.Any(i => staffIds.Contains(i.StaffId)) || (candidate.ClientId != null && a.ClientId == candidate.ClientId)))
            .Include(a => a.Items).Include(a => a.Client)
            .ToListAsync(ct);
        var hours = await db.StaffWorkingHours.AsNoTracking().Where(h => staffIds.Contains(h.StaffId)).ToListAsync(ct);
        var offs = await db.StaffTimeOff.AsNoTracking().Where(o => staffIds.Contains(o.StaffId) && o.Start < to && o.End > from).ToListAsync(ct);
        var hoursMap = hours.GroupBy(h => h.StaffId).ToDictionary(g => g.Key, g => (IReadOnlyList<StaffWorkingHours>)g.ToList());
        return ScheduleConflictDetector.Detect(candidate, existing, hoursMap, offs);
    }

    public async Task<IReadOnlyList<ScheduleConflict>> PreviewConflictsAsync(AppointmentDraft draft, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var appt = await BuildAsync(db, draft, ct);
        return await CheckConflictsAsync(db, appt, ct);
    }

    public async Task<SaveAppointmentResult> SaveAsync(AppointmentDraft draft, CancellationToken ct = default)
    {
        if (draft.Items.Count == 0) throw new BusinessRuleException("Add at least one service.");
        if (draft.ClientId is null && string.IsNullOrWhiteSpace(draft.GuestName))
            throw new BusinessRuleException("Choose a client or enter a guest name.");

        RequireCalendarRights(draft.Items.Select(i => i.StaffId), draft.Id is null ? Permissions.Actions.Create : Permissions.Actions.Edit);

        await using var db = _factory.Create();
        var appt = await BuildAsync(db, draft, ct);
        var warnings = await CheckConflictsAsync(db, appt, ct);
        var blocking = warnings.Any(w => w.Kind == ConflictKind.DoubleBooked) && !_settings.Current.AllowDoubleBooking;
        if ((warnings.Count > 0 && !draft.OverrideWarnings) || blocking)
            return new SaveAppointmentResult(false, appt, warnings);

        if (draft.Id is { } id)
        {
            var existing = await db.Appointments.Include(a => a.Items).FirstOrDefaultAsync(a => a.Id == id, ct)
                           ?? throw new BusinessRuleException("Appointment no longer exists.");
            if (existing.Status is AppointmentStatus.Completed) throw new BusinessRuleException("Completed appointments can't be changed.");
            db.AppointmentItems.RemoveRange(existing.Items);
            existing.ClientId = appt.ClientId;
            existing.GuestName = appt.GuestName;
            existing.GuestPhone = appt.GuestPhone;
            existing.Notes = appt.Notes;
            existing.Status = appt.Status;
            existing.Source = appt.Source;
            existing.DepositAmount = appt.DepositAmount;
            existing.DepositPaid = appt.DepositPaid;
            existing.DepositMethod = appt.DepositMethod;
            existing.Start = appt.Start;
            existing.End = appt.End;
            foreach (var item in appt.Items)
            {
                item.Id = Guid.NewGuid();
                item.AppointmentId = existing.Id;
                item.Service = null;
                item.Staff = null;
                db.AppointmentItems.Add(item);
            }
            _audit.Log(db, "Appointment.Updated", nameof(Appointment), existing.Id, $"{existing.Start:g}");
            await db.SaveChangesAsync(ct);
            return new SaveAppointmentResult(true, existing, warnings);
        }

        var created = 1;
        StripNavigation(appt);
        db.Appointments.Add(appt);

        if (draft.RepeatEveryWeeks > 0 && draft.RepeatOccurrences > 1)
        {
            var series = new RecurringSeries
            {
                IntervalWeeks = draft.RepeatEveryWeeks,
                Occurrences = draft.RepeatOccurrences,
                FirstStart = appt.Start,
                Description = $"Every {draft.RepeatEveryWeeks} week(s)"
            };
            db.RecurringSeries.Add(series);
            appt.RecurringSeriesId = series.Id;

            for (var n = 1; n < draft.RepeatOccurrences; n++)
            {
                var offset = TimeSpan.FromDays(7 * draft.RepeatEveryWeeks * n);
                var copy = CloneShifted(appt, offset);
                copy.RecurringSeriesId = series.Id;
                copy.Source = AppointmentSource.Recurring;
                copy.Status = AppointmentStatus.Booked;
                copy.DepositPaid = 0;
                var copyConflicts = await CheckConflictsAsync(db, copy, ct);
                if (copyConflicts.Any(c => c.Kind == ConflictKind.DoubleBooked) && !_settings.Current.AllowDoubleBooking) continue;
                db.Appointments.Add(copy);
                created++;
            }
        }

        _audit.Log(db, "Appointment.Created", nameof(Appointment), appt.Id, $"{appt.Start:g} ({created} occurrence(s))");
        await db.SaveChangesAsync(ct);
        return new SaveAppointmentResult(true, appt, warnings, created);
    }

    /// <summary>Drag-and-drop: move to a new start time and (optionally) a different stylist column.</summary>
    public async Task<SaveAppointmentResult> MoveAsync(Guid appointmentId, DateTime newStart, Guid? fromStaffId, Guid? toStaffId, bool force, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var appt = await db.Appointments.Include(a => a.Items).Include(a => a.Client)
            .FirstOrDefaultAsync(a => a.Id == appointmentId, ct) ?? throw new BusinessRuleException("Appointment not found.");
        if (appt.Status is AppointmentStatus.Completed or AppointmentStatus.Cancelled or AppointmentStatus.NoShow)
            throw new BusinessRuleException("Only upcoming appointments can be moved.");

        RequireCalendarRights(appt.Items.Select(i => i.StaffId).Append(toStaffId ?? Guid.Empty).Where(g => g != Guid.Empty), Permissions.Actions.Edit);

        var delta = newStart - appt.Start;
        foreach (var item in appt.Items)
        {
            item.Start = item.Start.Add(delta);
            if (toStaffId is { } to && (fromStaffId is null || item.StaffId == fromStaffId)) item.StaffId = to;
        }
        appt.RecalculateSpan();

        var warnings = await CheckConflictsAsync(db, appt, ct);
        var blocking = warnings.Any(w => w.Kind == ConflictKind.DoubleBooked) && !_settings.Current.AllowDoubleBooking;
        if ((warnings.Count > 0 && !force) || blocking) return new SaveAppointmentResult(false, appt, warnings);

        _audit.Log(db, "Appointment.Moved", nameof(Appointment), appt.Id, $"→ {appt.Start:g}");
        await db.SaveChangesAsync(ct);
        return new SaveAppointmentResult(true, appt, warnings);
    }

    /// <summary>Changes the length of an appointment's last service (drag the bottom edge).</summary>
    public async Task ResizeAsync(Guid appointmentId, int newTotalMinutes, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var appt = await db.Appointments.Include(a => a.Items).FirstAsync(a => a.Id == appointmentId, ct);
        var last = appt.Items.OrderBy(i => i.Start).LastOrDefault();
        if (last is null) return;
        var otherMinutes = (int)(last.Start - appt.Start).TotalMinutes;
        last.DurationMinutes = Math.Max(_settings.Current.CalendarSlotMinutes, newTotalMinutes - otherMinutes);
        appt.RecalculateSpan();
        await db.SaveChangesAsync(ct);
    }

    public async Task<Appointment> SetStatusAsync(Guid appointmentId, AppointmentStatus status, string? reason = null, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var appt = await db.Appointments.Include(a => a.Client).Include(a => a.Items)
            .FirstOrDefaultAsync(a => a.Id == appointmentId, ct) ?? throw new BusinessRuleException("Appointment not found.");
        if (!CanTransition(appt.Status, status))
            throw new BusinessRuleException($"Can't change an appointment from {appt.Status} to {status}.");
        if (status == AppointmentStatus.InService && appt.Status == AppointmentStatus.Completed && appt.TicketId is not null)
            throw new BusinessRuleException("This appointment has already been checked out.");

        var now = _clock.UtcNow;
        var previous = appt.Status;
        appt.Status = status;
        switch (status)
        {
            case AppointmentStatus.Confirmed: appt.ConfirmedAtUtc ??= now; break;
            case AppointmentStatus.CheckedIn: appt.CheckedInAtUtc ??= now; break;
            case AppointmentStatus.InService: appt.StartedAtUtc ??= now; break;
            case AppointmentStatus.Completed: appt.CompletedAtUtc = now; break;
            case AppointmentStatus.Cancelled: appt.CancellationReason = reason ?? ""; break;
            case AppointmentStatus.NoShow:
                if (appt.Client is not null) appt.Client.NoShowCount++;
                break;
        }
        if (previous == AppointmentStatus.NoShow && appt.Client is not null && appt.Client.NoShowCount > 0) appt.Client.NoShowCount--;

        _audit.Log(db, "Appointment.Status", nameof(Appointment), appt.Id, $"{previous} → {status} {reason}".Trim());
        await db.SaveChangesAsync(ct);
        return appt;
    }

    public async Task DeleteAsync(Guid appointmentId, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.For(Permissions.Modules.Calendar, Permissions.Actions.Delete)))
            throw new PermissionDeniedException("Calendar.Delete");
        await using var db = _factory.Create();
        var appt = await db.Appointments.FirstAsync(a => a.Id == appointmentId, ct);
        if (appt.TicketId is not null) throw new BusinessRuleException("This appointment has a sale attached; cancel it instead.");
        appt.IsDeleted = true;
        _audit.Log(db, "Appointment.Deleted", nameof(Appointment), appt.Id);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Creates a checked-in walk-in on the stylist who can start soonest (or the requested one).</summary>
    public async Task<SaveAppointmentResult> CreateWalkInAsync(Guid? clientId, string guestName, Guid serviceId, Guid? staffId, CancellationToken ct = default)
    {
        var now = RoundUp(_clock.Now, 5);
        var slot = await FindEarliestAsync(serviceId, now, staffId, ct)
                   ?? throw new BusinessRuleException("Nobody can fit this service in today.");
        var draft = new AppointmentDraft
        {
            ClientId = clientId,
            GuestName = clientId is null ? (string.IsNullOrWhiteSpace(guestName) ? "Walk-in" : guestName) : "",
            Start = slot.Start,
            Source = AppointmentSource.WalkIn,
            Status = AppointmentStatus.CheckedIn,
            OverrideWarnings = true,
            SendConfirmation = false,
            Items = { new AppointmentItemDraft { ServiceId = serviceId, StaffId = slot.StaffId } }
        };
        return await SaveAsync(draft, ct);
    }

    public async Task<AvailableSlot?> FindEarliestAsync(Guid serviceId, DateTime from, Guid? staffId, CancellationToken ct = default)
    {
        var slots = await GetAvailableSlotsAsync(serviceId, from.Date, staffId, from, ct);
        return slots.OrderBy(s => s.Start).FirstOrDefault();
    }

    /// <summary>Open slots for a service on a given day. Powers online booking, rebooking and walk-ins.</summary>
    public async Task<List<AvailableSlot>> GetAvailableSlotsAsync(Guid serviceId, DateTime date, Guid? staffId = null, DateTime? notBefore = null, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var service = await db.Services.AsNoTracking().FirstAsync(s => s.Id == serviceId, ct);
        var staffList = await db.Staff.AsNoTracking().Where(s => s.IsActive && s.IsBookable && (staffId == null || s.Id == staffId))
            .Include(s => s.WorkingHours).Include(s => s.ServiceOverrides).ToListAsync(ct);
        var day = date.Date;
        var appts = await db.Appointments.AsNoTracking().Where(a => !a.IsDeleted && a.Start < day.AddDays(1) && a.End > day)
            .Include(a => a.Items).ToListAsync(ct);
        var offs = await db.StaffTimeOff.AsNoTracking().Where(o => o.Start < day.AddDays(1) && o.End > day).ToListAsync(ct);
        var branch = await db.Branches.AsNoTracking().FirstOrDefaultAsync(ct);
        var busy = ScheduleConflictDetector.BusyMap(appts);
        var step = _settings.Current.CalendarSlotMinutes;

        var result = new List<AvailableSlot>();
        foreach (var s in staffList)
        {
            var ov = s.ServiceOverrides.FirstOrDefault(o => o.ServiceId == serviceId);
            if (ov is { CanPerform: false }) continue;
            var hours = s.WorkingHours.FirstOrDefault(h => h.Day == day.DayOfWeek);
            if (s.WorkingHours.Count > 0 && (hours is null || !hours.IsWorking)) continue;
            var open = day + (hours?.Start ?? branch?.OpensAt ?? TimeSpan.FromHours(9));
            var close = day + (hours?.End ?? branch?.ClosesAt ?? TimeSpan.FromHours(18));
            var staffBusy = busy.TryGetValue(s.Id, out var b) ? b : new List<TimeRange>();
            staffBusy.AddRange(offs.Where(o => o.StaffId == s.Id).Select(o => new TimeRange(o.Start, o.End)));
            var duration = ov?.DurationMinutes ?? service.DurationMinutes;
            foreach (var t in AvailabilityFinder.FreeSlots(staffBusy, open, close, duration, step, notBefore))
                result.Add(new AvailableSlot(s.Id, s.FullName, t));
        }
        return result;
    }

    /// <summary>After checkout: suggest the next visit date and the first free slot with the same stylist.</summary>
    public async Task<(RebookSuggestion Suggestion, AvailableSlot? Slot)> SuggestRebookAsync(Guid clientId, Guid serviceId, Guid? staffId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var service = await db.Services.AsNoTracking().FirstAsync(s => s.Id == serviceId, ct);
        var visits = await db.Appointments.AsNoTracking()
            .Where(a => a.ClientId == clientId && a.Status == AppointmentStatus.Completed && a.Items.Any(i => i.Service!.CategoryId == service.CategoryId))
            .Select(a => a.Start).ToListAsync(ct);
        var suggestion = RebookAdvisor.Suggest(_clock.Today, visits, service.RebookIntervalDays);

        for (var offset = 0; offset < 7; offset++)
        {
            var day = suggestion.SuggestedDate.AddDays(offset);
            var slots = await GetAvailableSlotsAsync(serviceId, day, staffId, null, ct);
            var first = slots.OrderBy(s => s.Start).FirstOrDefault();
            if (first is not null) return (suggestion, first);
        }
        return (suggestion, null);
    }

    private void RequireCalendarRights(IEnumerable<Guid> staffIds, string action)
    {
        var perm = Permissions.For(Permissions.Modules.Calendar, action);
        if (!_session.Has(perm)) throw new PermissionDeniedException(perm);
        var me = _session.CurrentStaff?.Id;
        if (me is not null && !_session.Has(Permissions.CalendarManageOthers) && staffIds.Any(id => id != me))
            throw new BusinessRuleException("You can only manage appointments in your own column.");
    }

    private static Appointment CloneShifted(Appointment source, TimeSpan offset)
    {
        var copy = new Appointment
        {
            BranchId = source.BranchId,
            ClientId = source.ClientId,
            GuestName = source.GuestName,
            GuestPhone = source.GuestPhone,
            Notes = source.Notes,
            BookedById = source.BookedById,
            DepositAmount = source.DepositAmount,
            Start = source.Start + offset,
            End = source.End + offset
        };
        foreach (var i in source.Items)
        {
            copy.Items.Add(new AppointmentItem
            {
                AppointmentId = copy.Id,
                ServiceId = i.ServiceId,
                StaffId = i.StaffId,
                Start = i.Start + offset,
                DurationMinutes = i.DurationMinutes,
                ProcessingOffsetMinutes = i.ProcessingOffsetMinutes,
                ProcessingMinutes = i.ProcessingMinutes,
                Price = i.Price,
                SortOrder = i.SortOrder
            });
        }
        return copy;
    }

    private static void StripNavigation(Appointment appt)
    {
        appt.Client = null;
        foreach (var i in appt.Items) { i.Service = null; i.Staff = null; i.Appointment = null; }
    }

    private static DateTime RoundUp(DateTime t, int minutes)
    {
        var ticks = TimeSpan.FromMinutes(minutes).Ticks;
        return new DateTime((t.Ticks + ticks - 1) / ticks * ticks, t.Kind);
    }
}
