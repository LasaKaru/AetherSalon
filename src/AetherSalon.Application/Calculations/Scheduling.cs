using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Application.Calculations;

public sealed record TimeRange(DateTime Start, DateTime End)
{
    public bool Overlaps(TimeRange other) => Start < other.End && other.Start < End;
    public TimeSpan Duration => End - Start;
}

public enum ConflictKind { DoubleBooked, OutsideWorkingHours, TimeOff, ClientOverlap }

public sealed record ScheduleConflict(ConflictKind Kind, Guid StaffId, string Message, Guid? OtherAppointmentId = null);

/// <summary>
/// Salon-aware conflict detection. A stylist is only "busy" during the active parts of a service;
/// colour processing time is free time, so a cut can be slotted in while a colour develops.
/// </summary>
public static class ScheduleConflictDetector
{
    public static IReadOnlyList<ScheduleConflict> Detect(
        Appointment candidate,
        IEnumerable<Appointment> existing,
        IReadOnlyDictionary<Guid, IReadOnlyList<StaffWorkingHours>> workingHours,
        IEnumerable<StaffTimeOff> timeOff)
    {
        var conflicts = new List<ScheduleConflict>();
        var others = existing.Where(a => a.Id != candidate.Id && a.IsActive).ToList();
        var offs = timeOff.ToList();

        foreach (var item in candidate.Items)
        {
            foreach (var seg in item.BusySegments())
            {
                var range = new TimeRange(seg.Start, seg.End);

                foreach (var other in others)
                foreach (var otherItem in other.Items.Where(i => i.StaffId == item.StaffId))
                foreach (var oSeg in otherItem.BusySegments())
                {
                    if (range.Overlaps(new TimeRange(oSeg.Start, oSeg.End)))
                    {
                        var who = other.ClientDisplayName;
                        conflicts.Add(new ScheduleConflict(ConflictKind.DoubleBooked, item.StaffId,
                            $"{item.Staff?.FullName ?? "Staff"} is already with {who} at {oSeg.Start:t}", other.Id));
                    }
                }

                if (workingHours.TryGetValue(item.StaffId, out var hours) && hours.Count > 0)
                {
                    var day = hours.FirstOrDefault(h => h.Day == seg.Start.DayOfWeek);
                    if (day is null || !day.IsWorking || seg.Start.TimeOfDay < day.Start || seg.End.TimeOfDay > day.End && seg.End.Date == seg.Start.Date)
                        conflicts.Add(new ScheduleConflict(ConflictKind.OutsideWorkingHours, item.StaffId,
                            $"{item.Staff?.FullName ?? "Staff"} is not scheduled to work at {seg.Start:t}"));
                }

                foreach (var off in offs.Where(o => o.StaffId == item.StaffId))
                    if (range.Overlaps(new TimeRange(off.Start, off.End)))
                        conflicts.Add(new ScheduleConflict(ConflictKind.TimeOff, item.StaffId,
                            $"{item.Staff?.FullName ?? "Staff"} is off ({off.Reason})"));
            }
        }

        if (candidate.ClientId is not null)
        {
            var span = new TimeRange(candidate.Start, candidate.End);
            foreach (var other in others.Where(o => o.ClientId == candidate.ClientId))
                if (span.Overlaps(new TimeRange(other.Start, other.End)))
                    conflicts.Add(new ScheduleConflict(ConflictKind.ClientOverlap, Guid.Empty,
                        $"Client already has an appointment at {other.Start:t}", other.Id));
        }

        return conflicts
            .GroupBy(c => (c.Kind, c.StaffId, c.OtherAppointmentId))
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>All busy ranges per staff for a set of appointments.</summary>
    public static Dictionary<Guid, List<TimeRange>> BusyMap(IEnumerable<Appointment> appointments)
    {
        var map = new Dictionary<Guid, List<TimeRange>>();
        foreach (var a in appointments.Where(a => a.IsActive && a.Status != AppointmentStatus.Completed))
        foreach (var i in a.Items)
        foreach (var s in i.BusySegments())
        {
            if (!map.TryGetValue(i.StaffId, out var list)) map[i.StaffId] = list = new List<TimeRange>();
            list.Add(new TimeRange(s.Start, s.End));
        }
        return map;
    }
}

/// <summary>Finds open slots on the book (used for online booking, rebooking and walk-ins).</summary>
public static class AvailabilityFinder
{
    public static IEnumerable<DateTime> FreeSlots(
        IReadOnlyList<TimeRange> busy, DateTime dayStart, DateTime dayEnd, int durationMinutes, int stepMinutes, DateTime? notBefore = null)
    {
        var duration = TimeSpan.FromMinutes(durationMinutes);
        var t = dayStart;
        if (notBefore is { } nb && nb > t)
        {
            var minutes = (int)Math.Ceiling((nb - dayStart).TotalMinutes / stepMinutes) * stepMinutes;
            t = dayStart.AddMinutes(minutes);
        }
        for (; t + duration <= dayEnd; t = t.AddMinutes(stepMinutes))
        {
            var candidate = new TimeRange(t, t + duration);
            if (!busy.Any(b => b.Overlaps(candidate))) yield return t;
        }
    }

    public static DateTime? Earliest(IReadOnlyList<TimeRange> busy, DateTime from, DateTime dayEnd, int durationMinutes)
    {
        var t = from;
        var duration = TimeSpan.FromMinutes(durationMinutes);
        foreach (var b in busy.Where(b => b.End > from).OrderBy(b => b.Start))
        {
            if (b.Start >= t + duration) break;
            if (b.End > t) t = b.End;
        }
        return t + duration <= dayEnd ? t : null;
    }
}

public sealed record WaitEstimate(Guid EntryId, Guid? StaffId, DateTime EstimatedStart, TimeSpan Wait);

/// <summary>
/// Simulates the walk-in queue: each waiting client (in arrival order) is assigned to the
/// first eligible stylist who frees up, and that time is then reserved for them.
/// </summary>
public static class WaitTimeEstimator
{
    public static IReadOnlyList<WaitEstimate> Estimate(
        DateTime now,
        IEnumerable<WaitlistEntry> queue,
        IReadOnlyDictionary<Guid, List<TimeRange>> busyByStaff,
        IReadOnlyCollection<Guid> availableStaff,
        Func<WaitlistEntry, int> durationOf,
        Func<WaitlistEntry, Guid, bool> canServe,
        DateTime closingTime)
    {
        var busy = availableStaff.ToDictionary(s => s,
            s => busyByStaff.TryGetValue(s, out var l) ? new List<TimeRange>(l) : new List<TimeRange>());
        var results = new List<WaitEstimate>();

        foreach (var entry in queue.Where(e => e.Status == WaitlistStatus.Waiting).OrderBy(e => e.AddedAt))
        {
            var duration = Math.Max(15, durationOf(entry));
            DateTime? best = null;
            Guid? bestStaff = null;
            var candidates = entry.PreferredStaffId is { } pref && busy.ContainsKey(pref)
                ? new[] { pref }
                : busy.Keys.Where(s => canServe(entry, s)).ToArray();

            foreach (var s in candidates)
            {
                var start = AvailabilityFinder.Earliest(busy[s], now, closingTime.AddHours(6), duration);
                if (start is not null && (best is null || start < best)) { best = start; bestStaff = s; }
            }

            if (best is null || bestStaff is null)
            {
                results.Add(new WaitEstimate(entry.Id, null, closingTime, closingTime - now));
                continue;
            }
            busy[bestStaff.Value].Add(new TimeRange(best.Value, best.Value.AddMinutes(duration)));
            results.Add(new WaitEstimate(entry.Id, bestStaff, best.Value, best.Value - now));
        }
        return results;
    }
}

public sealed record RebookSuggestion(DateTime SuggestedDate, int IntervalDays, string Reason);

public static class RebookAdvisor
{
    /// <summary>
    /// Uses the client's own visit rhythm when there's enough history (median gap of the last visits),
    /// otherwise the service's recommended interval.
    /// </summary>
    public static RebookSuggestion Suggest(DateTime today, IReadOnlyList<DateTime> pastVisitDates, int serviceIntervalDays)
    {
        var visits = pastVisitDates.Select(d => d.Date).Distinct().OrderBy(d => d).TakeLast(6).ToList();
        if (visits.Count >= 3)
        {
            var gaps = visits.Zip(visits.Skip(1), (a, b) => (b - a).Days).Where(g => g > 3).OrderBy(g => g).ToList();
            if (gaps.Count > 0)
            {
                var median = gaps[gaps.Count / 2];
                return new RebookSuggestion(today.AddDays(median), median, $"Usually visits every {median} days");
            }
        }
        var interval = serviceIntervalDays > 0 ? serviceIntervalDays : 42;
        return new RebookSuggestion(today.AddDays(interval), interval, $"Recommended every {interval / 7} weeks");
    }
}
