using AetherSalon.Application.Abstractions;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

public sealed record HourBucket(int Hour, decimal Revenue, int Appointments);

public sealed record StaffToday(Guid StaffId, string Name, string Initials, string Color, decimal Revenue, int Clients, double BookedPercent, bool ClockedIn);

public sealed class DashboardSnapshot
{
    public decimal RevenueToday { get; init; }
    public decimal RevenueSameDayLastWeek { get; init; }
    public decimal ServiceRevenue { get; init; }
    public decimal RetailRevenue { get; init; }
    public decimal TipsToday { get; init; }
    public int TicketsToday { get; init; }
    public decimal AverageTicket { get; init; }
    public int AppointmentsToday { get; init; }
    public int Completed { get; init; }
    public int InService { get; init; }
    public int CheckedIn { get; init; }
    public int Upcoming { get; init; }
    public int NoShows { get; init; }
    public int WalkIns { get; init; }
    public int NewClients { get; init; }
    public double UtilizationPercent { get; init; }
    public decimal MonthToDate { get; init; }
    public decimal BookedValueRemaining { get; init; }
    public int LowStockCount { get; init; }
    public int WaitingCount { get; init; }
    public int OpenTickets { get; init; }
    public List<HourBucket> Hourly { get; init; } = new();
    public List<StaffToday> Staff { get; init; } = new();
    public List<Appointment> NextAppointments { get; init; } = new();
    public List<Client> Birthdays { get; init; } = new();

    public double RevenueChangePercent => RevenueSameDayLastWeek == 0 ? 0 : (double)((RevenueToday - RevenueSameDayLastWeek) / RevenueSameDayLastWeek * 100);
}

public sealed class StylistSnapshot
{
    public decimal SalesToday { get; init; }
    public decimal CommissionToday { get; init; }
    public decimal TipsToday { get; init; }
    public decimal CommissionPeriod { get; init; }
    public decimal TipsPeriod { get; init; }
    public int ClientsToday { get; init; }
    public int RemainingToday { get; init; }
    public List<Appointment> MyDay { get; init; } = new();
    public bool ClockedIn { get; init; }
}

public class DashboardService
{
    private readonly IAppDbContextFactory _factory;
    private readonly IClock _clock;

    public DashboardService(IAppDbContextFactory factory, IClock clock)
    {
        _factory = factory;
        _clock = clock;
    }

    public async Task<DashboardSnapshot> GetBusinessSnapshotAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var now = _clock.Now;
        var today = now.Date;
        var tomorrow = today.AddDays(1);
        var lastWeek = today.AddDays(-7);
        var monthStart = new DateTime(today.Year, today.Month, 1);

        var tickets = await db.Tickets.AsNoTracking().Include(t => t.Lines)
            .Where(t => t.Status == TicketStatus.Paid && t.ClosedAt >= monthStart && t.ClosedAt < tomorrow).ToListAsync(ct);
        var lastWeekTotal = (await db.Tickets.AsNoTracking()
                .Where(t => t.Status == TicketStatus.Paid && t.ClosedAt >= lastWeek && t.ClosedAt < lastWeek.AddHours(now.TimeOfDay.TotalHours))
                .Select(t => new { t.Total, t.TipTotal }).ToListAsync(ct))
            .Sum(t => t.Total - t.TipTotal);
        var todays = tickets.Where(t => t.ClosedAt >= today).ToList();

        var appts = await db.Appointments.AsNoTracking().Include(a => a.Client).Include(a => a.Items).ThenInclude(i => i.Service)
            .Include(a => a.Items).ThenInclude(i => i.Staff)
            .Where(a => !a.IsDeleted && a.Start >= today && a.Start < tomorrow).AsSplitQuery().ToListAsync(ct);
        var staff = await db.Staff.AsNoTracking().Include(s => s.WorkingHours).Where(s => s.IsActive && s.IsBookable && !s.IsDeleted)
            .OrderBy(s => s.SortOrder).ToListAsync(ct);
        var openShifts = (await db.TimeClock.AsNoTracking().Where(t => t.ClockOutUtc == null).Select(t => t.StaffId).ToListAsync(ct)).ToHashSet();
        var products = await db.Products.AsNoTracking().Where(p => p.IsActive && !p.IsDeleted).Select(p => new { p.QuantityOnHand, p.ReorderLevel }).ToListAsync(ct);
        var waiting = await db.Waitlist.CountAsync(w => w.Status == WaitlistStatus.Waiting && w.AddedAt >= today, ct);
        var openTickets = await db.Tickets.CountAsync(t => t.Status == TicketStatus.Open || t.Status == TicketStatus.PartiallyPaid, ct);
        var birthdays = (await db.Clients.AsNoTracking().Where(c => !c.IsDeleted && c.Birthday != null).ToListAsync(ct))
            .Where(c => c.Birthday!.Value.Month == today.Month && c.Birthday.Value.Day >= today.Day && c.Birthday.Value.Day < today.Day + 7)
            .OrderBy(c => c.Birthday!.Value.Day).Take(6).ToList();
        var newClients = await db.Clients.CountAsync(c => c.FirstVisit >= today, ct);

        var active = appts.Where(a => a.IsActive).ToList();
        var revenue = todays.Sum(t => t.Total - t.TipTotal);

        var hourly = Enumerable.Range(8, 13).Select(h => new HourBucket(h,
            todays.Where(t => t.ClosedAt!.Value.Hour == h).Sum(t => t.Total - t.TipTotal),
            active.Count(a => a.Start.Hour == h))).ToList();

        var staffRows = staff.Select(s =>
        {
            var lines = todays.SelectMany(t => t.Lines).Where(l => l.StaffId == s.Id).ToList();
            var booked = active.SelectMany(a => a.Items).Where(i => i.StaffId == s.Id).Sum(i => i.DurationMinutes);
            var hours = s.WorkingHours.FirstOrDefault(w => w.Day == today.DayOfWeek);
            var available = hours is { IsWorking: true } ? (hours.End - hours.Start).TotalMinutes : s.WorkingHours.Count == 0 ? 540 : 0;
            var clients = todays.Where(t => t.Lines.Any(l => l.StaffId == s.Id)).Select(t => t.ClientId).Distinct().Count();
            return new StaffToday(s.Id, s.FullName, s.Initials, s.Color, lines.Sum(l => l.NetExTax), clients,
                available <= 0 ? 0 : Math.Min(100, Math.Round(booked / available * 100, 0)), openShifts.Contains(s.Id));
        }).OrderByDescending(s => s.Revenue).ToList();

        var totalAvailable = staff.Sum(s =>
        {
            var h = s.WorkingHours.FirstOrDefault(w => w.Day == today.DayOfWeek);
            return h is { IsWorking: true } ? (h.End - h.Start).TotalMinutes : s.WorkingHours.Count == 0 ? 540 : 0;
        });
        var totalBooked = active.SelectMany(a => a.Items).Sum(i => i.DurationMinutes);

        return new DashboardSnapshot
        {
            RevenueToday = revenue,
            RevenueSameDayLastWeek = lastWeekTotal,
            ServiceRevenue = todays.SelectMany(t => t.Lines).Where(l => l.Type == TicketLineType.Service).Sum(l => l.NetExTax),
            RetailRevenue = todays.SelectMany(t => t.Lines).Where(l => l.Type == TicketLineType.Product).Sum(l => l.NetExTax),
            TipsToday = todays.Sum(t => t.TipTotal),
            TicketsToday = todays.Count,
            AverageTicket = todays.Count == 0 ? 0 : Math.Round(revenue / todays.Count, 2),
            AppointmentsToday = active.Count,
            Completed = active.Count(a => a.Status == AppointmentStatus.Completed),
            InService = active.Count(a => a.Status == AppointmentStatus.InService),
            CheckedIn = active.Count(a => a.Status == AppointmentStatus.CheckedIn),
            Upcoming = active.Count(a => a.Status is AppointmentStatus.Booked or AppointmentStatus.Confirmed && a.Start >= now),
            NoShows = appts.Count(a => a.Status == AppointmentStatus.NoShow),
            WalkIns = active.Count(a => a.Source == AppointmentSource.WalkIn),
            NewClients = newClients,
            UtilizationPercent = totalAvailable <= 0 ? 0 : Math.Round(Math.Min(100, totalBooked / totalAvailable * 100), 0),
            MonthToDate = tickets.Sum(t => t.Total - t.TipTotal),
            BookedValueRemaining = active.Where(a => a.Status is not AppointmentStatus.Completed).Sum(a => a.TotalValue),
            LowStockCount = products.Count(p => p.QuantityOnHand <= p.ReorderLevel),
            WaitingCount = waiting,
            OpenTickets = openTickets,
            Hourly = hourly,
            Staff = staffRows,
            NextAppointments = active.Where(a => a.End >= now && a.Status != AppointmentStatus.Completed).OrderBy(a => a.Start).Take(8).ToList(),
            Birthdays = birthdays
        };
    }

    public async Task<StylistSnapshot> GetStylistSnapshotAsync(Guid staffId, DateTime periodStart, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var now = _clock.Now;
        var today = now.Date;
        var appts = await db.Appointments.AsNoTracking().Include(a => a.Client).Include(a => a.Items).ThenInclude(i => i.Service)
            .Where(a => !a.IsDeleted && a.Start >= today && a.Start < today.AddDays(1) && a.Items.Any(i => i.StaffId == staffId))
            .AsSplitQuery().ToListAsync(ct);
        var commissions = await db.CommissionEntries.AsNoTracking().Where(c => c.StaffId == staffId && !c.IsDeleted && c.Date >= periodStart).ToListAsync(ct);
        var tips = await db.TipAllocations.AsNoTracking().Where(t => t.StaffId == staffId && !t.IsDeleted && t.Date >= periodStart).ToListAsync(ct);
        var clockedIn = await db.TimeClock.AnyAsync(t => t.StaffId == staffId && t.ClockOutUtc == null, ct);

        return new StylistSnapshot
        {
            SalesToday = commissions.Where(c => c.Date >= today).Sum(c => c.Basis),
            CommissionToday = commissions.Where(c => c.Date >= today).Sum(c => c.Amount),
            TipsToday = tips.Where(t => t.Date >= today).Sum(t => t.Amount),
            CommissionPeriod = commissions.Sum(c => c.Amount),
            TipsPeriod = tips.Sum(t => t.Amount),
            ClientsToday = appts.Count(a => a.Status == AppointmentStatus.Completed),
            RemainingToday = appts.Count(a => a.IsActive && a.Status != AppointmentStatus.Completed),
            MyDay = appts.Where(a => a.IsActive).OrderBy(a => a.Start).ToList(),
            ClockedIn = clockedIn
        };
    }
}
