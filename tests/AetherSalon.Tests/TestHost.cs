using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Reporting;
using AetherSalon.Application.Services;
using AetherSalon.Application.Settings;
using AetherSalon.Domain.Enums;
using AetherSalon.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AetherSalon.Tests;

public sealed class FixedClock : IClock
{
    public DateTime Now { get; set; }
    public DateTime UtcNow => Now.ToUniversalTime();
    public DateTime Today => Now.Date;
}

/// <summary>A fully wired application over a private in-memory SQLite database with the demo salon seeded.</summary>
public sealed class TestHost : IAsyncDisposable
{
    private readonly SqliteConnection _connection;

    public AppDbContextFactory Factory { get; }
    public FixedClock Clock { get; }
    public SessionContext Session { get; } = new();
    public SettingsService Settings { get; }
    public IPinHasher Hasher { get; } = new Pbkdf2PinHasher();
    public IAuditLogger Audit { get; }

    private TestHost(SqliteConnection connection, DateTime now)
    {
        _connection = connection;
        Factory = new AppDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        Clock = new FixedClock { Now = now };
        Settings = new SettingsService(Factory);
        Audit = new AuditLogger(Session, Clock);
    }

    public static async Task<TestHost> CreateAsync(bool seed = true)
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        // Mid-afternoon on a Wednesday so "today" has past, current and upcoming appointments.
        var now = NextWeekday(DateTime.Today, DayOfWeek.Wednesday).AddHours(14).AddMinutes(10);
        var host = new TestHost(conn, now);
        await using (var db = host.Factory.CreateConcrete())
            await DbSeeder.InitializeAsync(db, host.Hasher, seed, now);
        await host.Settings.LoadAsync();
        await using (var db = host.Factory.CreateConcrete())
            host.Session.SetBranch((await db.Branches.FirstAsync()).Id);
        return host;
    }

    private static DateTime NextWeekday(DateTime from, DayOfWeek day)
    {
        var d = from;
        while (d.DayOfWeek != day) d = d.AddDays(1);
        return d;
    }

    public async Task LoginAsAsync(string firstName)
    {
        await using var db = Factory.CreateConcrete();
        var staff = await db.Staff.Include(s => s.Role).FirstAsync(s => s.FirstName == firstName);
        Session.SignIn(staff, staff.Role!);
    }

    public AuthService Auth() => new(Factory, Hasher, Session, Audit, Clock);
    public NotificationService Notifications() => new(Factory, Array.Empty<IMessageSender>(), Settings, Clock, NullLogger<NotificationService>.Instance);
    public AppointmentService Appointments() => new(Factory, Session, Audit, Clock, Settings);
    public CheckoutService Checkout() => new(Factory, Session, Audit, Clock, Settings);
    public ClientService Clients() => new(Factory, Session, Audit, Clock);
    public InventoryService Inventory() => new(Factory, Session, Audit, Clock);
    public PurchasingService Purchasing() => new(Factory, Session, Audit, Clock, Inventory());
    public StaffService Staff() => new(Factory, Session, Audit, Clock, Hasher, Settings);
    public DailyCloseService DailyClose() => new(Factory, Session, Audit, Clock, Settings);
    public DashboardService Dashboard() => new(Factory, Clock);
    public WaitlistService Waitlist() => new(Factory, Session, Clock, Appointments(), Notifications());
    public MarketingService Marketing() => new(Factory, Session, Audit, Clock);
    public AdminService Admin() => new(Factory, Session, Audit, Settings);

    public ReportService Reports() => new(Factory, Session, Clock, new IReportDataSource[]
    {
        new SalesDataSource(), new PaymentsDataSource(), new AppointmentsDataSource(), new StaffEarningsDataSource(),
        new ClientsDataSource(Clock), new InventoryDataSource(), new StockMovementsDataSource(), new ExpensesDataSource()
    });

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
}
