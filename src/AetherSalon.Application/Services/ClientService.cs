using AetherSalon.Application.Abstractions;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

public sealed record VisitHistoryRow(DateTime Date, string Services, string Staff, decimal Total, string TicketNumber, AppointmentStatus? Status, Guid? TicketId, Guid? AppointmentId);

public sealed class ClientProfile
{
    public required Client Client { get; init; }
    public List<VisitHistoryRow> History { get; init; } = new();
    public List<Appointment> Upcoming { get; init; } = new();
    public List<ColorFormula> Formulas { get; init; } = new();
    public List<ClientPhoto> Photos { get; init; } = new();
    public List<ClientNote> Notes { get; init; } = new();
    public List<ClientPackage> Packages { get; init; } = new();
    public ClientMembership? Membership { get; init; }
    public List<GiftCard> GiftCards { get; init; } = new();
    public List<LoyaltyTransaction> Loyalty { get; init; } = new();
    public List<Client> Household { get; init; } = new();
    public List<(string Name, int Count)> FavouriteServices { get; init; } = new();
    public decimal AverageTicket { get; init; }
    public int? AverageDaysBetweenVisits { get; init; }
    public string Segment { get; init; } = "New";
}

public class ClientService
{
    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IAuditLogger _audit;
    private readonly IClock _clock;
    private readonly IFileStorage? _files;

    public ClientService(IAppDbContextFactory factory, ISessionContext session, IAuditLogger audit, IClock clock, IFileStorage? files = null)
    {
        _factory = factory;
        _session = session;
        _audit = audit;
        _clock = clock;
        _files = files;
    }

    /// <summary>Fast search by name, phone or email. Matches each word independently ("ann sm" finds "Anna Smith").</summary>
    public async Task<List<Client>> SearchAsync(string? query, int take = 100, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var q = db.Clients.AsNoTracking().Where(c => !c.IsDeleted);
        foreach (var term in (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var t = term.ToLower();
            q = q.Where(c => c.FirstName.ToLower().Contains(t) || c.LastName.ToLower().Contains(t) || c.Phone.Contains(t) || c.Email.ToLower().Contains(t) || c.Tags.ToLower().Contains(t));
        }
        var list = await q.Include(c => c.PreferredStaff).OrderByDescending(c => c.LastVisit).ThenBy(c => c.FirstName).Take(take).ToListAsync(ct);
        if (!_session.Has(Permissions.ClientsViewContact))
            foreach (var c in list) { c.Phone = Mask(c.Phone); c.Email = Mask(c.Email); }
        return list;
    }

    public static string Mask(string value) => string.IsNullOrEmpty(value) || value.Length <= 4 ? value : new string('•', value.Length - 4) + value[^4..];

    public static string Segment(Client c, DateTime today)
    {
        if (c.VisitCount == 0) return "New";
        var since = c.LastVisit is null ? int.MaxValue : (today - c.LastVisit.Value.Date).Days;
        if (c.LifetimeSpend >= 2000 && since <= 90) return "VIP";
        if (since <= 60) return "Active";
        if (since <= 120) return "At risk";
        return "Lapsed";
    }

    public async Task<ClientProfile?> GetProfileAsync(Guid clientId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var client = await db.Clients.AsNoTracking().Include(c => c.PreferredStaff).FirstOrDefaultAsync(c => c.Id == clientId, ct);
        if (client is null) return null;
        if (!_session.Has(Permissions.ClientsViewContact)) { client.Phone = Mask(client.Phone); client.Email = Mask(client.Email); }

        var today = _clock.Today;
        var appts = await db.Appointments.AsNoTracking().Where(a => a.ClientId == clientId && !a.IsDeleted)
            .Include(a => a.Items).ThenInclude(i => i.Service).Include(a => a.Items).ThenInclude(i => i.Staff)
            .AsSplitQuery().ToListAsync(ct);
        var tickets = await db.Tickets.AsNoTracking().Where(t => t.ClientId == clientId && !t.IsDeleted && t.Status != TicketStatus.Voided)
            .Include(t => t.Lines).AsSplitQuery().ToListAsync(ct);

        var history = new List<VisitHistoryRow>();
        foreach (var t in tickets)
        {
            history.Add(new VisitHistoryRow(t.ClosedAt ?? t.OpenedAt,
                string.Join(", ", t.Lines.Select(l => l.Description)),
                string.Join(", ", t.Lines.Select(l => l.StaffName).Where(n => n != "").Distinct()),
                t.Total, t.Number, null, t.Id, t.AppointmentId));
        }
        foreach (var a in appts.Where(a => a.Start < _clock.Now && a.TicketId is null))
        {
            history.Add(new VisitHistoryRow(a.Start, string.Join(", ", a.Items.Select(i => i.Service?.Name)),
                string.Join(", ", a.Items.Select(i => i.Staff?.FirstName).Distinct()), a.TotalValue, "", a.Status, null, a.Id));
        }

        var visitDates = tickets.Where(t => t.Status == TicketStatus.Paid).Select(t => (t.ClosedAt ?? t.OpenedAt).Date).Distinct().OrderBy(d => d).ToList();
        int? avgGap = visitDates.Count >= 2 ? (int)visitDates.Zip(visitDates.Skip(1), (a, b) => (b - a).TotalDays).Average() : null;

        var favourite = tickets.SelectMany(t => t.Lines).Where(l => l.Type == TicketLineType.Service)
            .GroupBy(l => l.Description).Select(g => (g.Key, g.Count())).OrderByDescending(x => x.Item2).Take(5).ToList();

        var membershipList = await db.ClientMemberships.AsNoTracking().Include(m => m.Plan).Where(m => m.ClientId == clientId).ToListAsync(ct);
        var household = client.HouseholdId is null ? new List<Client>()
            : await db.Clients.AsNoTracking().Where(c => c.HouseholdId == client.HouseholdId && c.Id != clientId && !c.IsDeleted).ToListAsync(ct);

        var paid = tickets.Where(t => t.Status == TicketStatus.Paid).ToList();
        return new ClientProfile
        {
            Client = client,
            History = history.OrderByDescending(h => h.Date).ToList(),
            Upcoming = appts.Where(a => a.Start >= _clock.Now && a.IsActive).OrderBy(a => a.Start).ToList(),
            Formulas = await db.ColorFormulas.AsNoTracking().Include(f => f.Components).Where(f => f.ClientId == clientId && !f.IsDeleted).OrderByDescending(f => f.Date).ToListAsync(ct),
            Photos = await db.ClientPhotos.AsNoTracking().Where(p => p.ClientId == clientId && !p.IsDeleted).OrderByDescending(p => p.TakenOn).ToListAsync(ct),
            Notes = await db.ClientNotes.AsNoTracking().Where(n => n.ClientId == clientId && !n.IsDeleted).OrderByDescending(n => n.Date).ToListAsync(ct),
            Packages = await db.ClientPackages.AsNoTracking().Include(p => p.Items).Where(p => p.ClientId == clientId && !p.IsDeleted).OrderByDescending(p => p.PurchasedOn).ToListAsync(ct),
            Membership = membershipList.FirstOrDefault(m => m.IsActiveOn(today)),
            GiftCards = await db.GiftCards.AsNoTracking().Where(g => g.PurchaserClientId == clientId).OrderByDescending(g => g.IssuedOn).ToListAsync(ct),
            Loyalty = await db.LoyaltyTransactions.AsNoTracking().Where(l => l.ClientId == clientId).OrderByDescending(l => l.Date).Take(50).ToListAsync(ct),
            Household = household,
            FavouriteServices = favourite,
            AverageTicket = paid.Count == 0 ? 0 : Math.Round(paid.Average(t => t.Total - t.TipTotal), 2),
            AverageDaysBetweenVisits = avgGap,
            Segment = Segment(client, today)
        };
    }

    public async Task<Client> SaveAsync(Client client, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(client.FirstName)) throw new BusinessRuleException("First name is required.");
        await using var db = _factory.Create();
        var existing = await db.Clients.FirstOrDefaultAsync(c => c.Id == client.Id, ct);
        if (existing is null)
        {
            if (!_session.Has(Permissions.For(Permissions.Modules.Clients, Permissions.Actions.Create)))
                throw new PermissionDeniedException("Clients.Create");
            if (!string.IsNullOrWhiteSpace(client.Phone))
            {
                var digits = new string(client.Phone.Where(char.IsDigit).ToArray());
                var dupes = await db.Clients.AsNoTracking().Where(c => !c.IsDeleted && c.Phone != "").Select(c => new { c.Phone, c.FirstName, c.LastName }).ToListAsync(ct);
                var dupe = dupes.FirstOrDefault(d => new string(d.Phone.Where(char.IsDigit).ToArray()) == digits);
                if (dupe is not null) throw new BusinessRuleException($"{dupe.FirstName} {dupe.LastName} already uses this phone number.");
            }
            client.PreferredStaff = null;
            client.Household = null;
            db.Clients.Add(client);
            _audit.Log(db, "Client.Created", nameof(Client), client.Id, client.FullName);
        }
        else
        {
            if (!_session.Has(Permissions.For(Permissions.Modules.Clients, Permissions.Actions.Edit)))
                throw new PermissionDeniedException("Clients.Edit");
            existing.FirstName = client.FirstName.Trim();
            existing.LastName = client.LastName.Trim();
            if (!client.Phone.Contains('•')) existing.Phone = client.Phone.Trim();
            if (!client.Email.Contains('•')) existing.Email = client.Email.Trim();
            existing.Birthday = client.Birthday;
            existing.Gender = client.Gender;
            existing.PreferredStaffId = client.PreferredStaffId;
            existing.Allergies = client.Allergies;
            existing.Preferences = client.Preferences;
            existing.Notes = client.Notes;
            existing.Tags = client.Tags;
            existing.ReferralSource = client.ReferralSource;
            existing.MarketingOptIn = client.MarketingOptIn;
            existing.PreferredChannel = client.PreferredChannel;
            existing.HouseholdId = client.HouseholdId;
            existing.PhotoPath = client.PhotoPath;
            _audit.Log(db, "Client.Updated", nameof(Client), client.Id, client.FullName);
        }
        await db.SaveChangesAsync(ct);
        return existing ?? client;
    }

    public async Task DeleteAsync(Guid clientId, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.For(Permissions.Modules.Clients, Permissions.Actions.Delete)))
            throw new PermissionDeniedException("Clients.Delete");
        await using var db = _factory.Create();
        var c = await db.Clients.FirstAsync(x => x.Id == clientId, ct);
        c.IsDeleted = true;
        _audit.Log(db, "Client.Deleted", nameof(Client), c.Id, c.FullName);
        await db.SaveChangesAsync(ct);
    }

    public async Task<ClientNote> AddNoteAsync(Guid clientId, string text, bool isAlert, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var note = new ClientNote
        {
            ClientId = clientId, Text = text.Trim(), IsAlert = isAlert, Date = _clock.Now,
            StaffId = _session.CurrentStaff?.Id, StaffName = _session.CurrentStaff?.FullName ?? ""
        };
        db.ClientNotes.Add(note);
        await db.SaveChangesAsync(ct);
        return note;
    }

    public async Task<ColorFormula> SaveFormulaAsync(ColorFormula formula, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var existing = await db.ColorFormulas.Include(f => f.Components).FirstOrDefaultAsync(f => f.Id == formula.Id, ct);
        if (existing is not null)
        {
            db.ColorFormulaComponents.RemoveRange(existing.Components);
            existing.Title = formula.Title;
            existing.Developer = formula.Developer;
            existing.ProcessingMinutes = formula.ProcessingMinutes;
            existing.Technique = formula.Technique;
            existing.Result = formula.Result;
            existing.Date = formula.Date;
            foreach (var c in formula.Components)
                db.ColorFormulaComponents.Add(new ColorFormulaComponent { ColorFormulaId = existing.Id, ProductId = c.ProductId, Shade = c.Shade, Amount = c.Amount, Unit = c.Unit });
        }
        else
        {
            formula.StaffId ??= _session.CurrentStaff?.Id;
            if (string.IsNullOrEmpty(formula.StaffName)) formula.StaffName = _session.CurrentStaff?.FullName ?? "";
            foreach (var c in formula.Components) c.ColorFormulaId = formula.Id;
            db.ColorFormulas.Add(formula);
        }
        _audit.Log(db, "Client.Formula", nameof(ColorFormula), formula.Id, formula.Summary);
        await db.SaveChangesAsync(ct);
        return existing ?? formula;
    }

    public async Task<ClientPhoto> AddPhotoAsync(Guid clientId, string sourceFile, PhotoKind kind, string caption, Guid? pairId = null, CancellationToken ct = default)
    {
        var stored = _files is null ? sourceFile : await _files.SaveAsync(sourceFile, $"clients/{clientId:N}", ct);
        await using var db = _factory.Create();
        var photo = new ClientPhoto { ClientId = clientId, FilePath = stored, Kind = kind, Caption = caption, TakenOn = _clock.Today, PairId = pairId };
        db.ClientPhotos.Add(photo);
        if (kind == PhotoKind.Profile)
        {
            var c = await db.Clients.FirstAsync(x => x.Id == clientId, ct);
            c.PhotoPath = stored;
        }
        await db.SaveChangesAsync(ct);
        return photo;
    }

    public async Task DeletePhotoAsync(Guid photoId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var p = await db.ClientPhotos.FirstAsync(x => x.Id == photoId, ct);
        p.IsDeleted = true;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Links two clients into the same household (family / group bookings).</summary>
    public async Task LinkHouseholdAsync(Guid clientId, Guid otherClientId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var a = await db.Clients.FirstAsync(c => c.Id == clientId, ct);
        var b = await db.Clients.FirstAsync(c => c.Id == otherClientId, ct);
        var householdId = a.HouseholdId ?? b.HouseholdId;
        if (householdId is null)
        {
            var h = new Household { Name = $"{a.LastName} family" };
            db.Households.Add(h);
            householdId = h.Id;
        }
        a.HouseholdId = householdId;
        b.HouseholdId = householdId;
        await db.SaveChangesAsync(ct);
    }

    public async Task AdjustLoyaltyAsync(Guid clientId, int points, string note, CancellationToken ct = default)
    {
        if (!_session.Has(Permissions.For(Permissions.Modules.Marketing, Permissions.Actions.Edit)))
            throw new PermissionDeniedException("Marketing.Edit");
        await using var db = _factory.Create();
        var c = await db.Clients.FirstAsync(x => x.Id == clientId, ct);
        c.LoyaltyPoints = Math.Max(0, c.LoyaltyPoints + points);
        db.LoyaltyTransactions.Add(new LoyaltyTransaction
        {
            ClientId = clientId, Points = points, BalanceAfter = c.LoyaltyPoints, Date = _clock.Now,
            Type = points >= 0 ? LoyaltyTransactionType.Bonus : LoyaltyTransactionType.Adjust, Note = note
        });
        _audit.Log(db, "Loyalty.Adjusted", nameof(Client), clientId, $"{points:+#;-#;0} {note}");
        await db.SaveChangesAsync(ct);
    }
}
