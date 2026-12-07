using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Reporting;
using AetherSalon.Application.Services;
using AetherSalon.Application.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace AetherSalon.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddAetherApplication(this IServiceCollection services)
    {
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<ISessionContext, SessionContext>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IPinHasher, Pbkdf2PinHasher>();
        services.AddSingleton<IAuditLogger, AuditLogger>();

        services.AddTransient<AuthService>();
        services.AddTransient<AppointmentService>();
        services.AddTransient<WaitlistService>();
        services.AddTransient<CheckoutService>();
        services.AddTransient<ClientService>();
        services.AddTransient<StaffService>();
        services.AddTransient<CatalogService>();
        services.AddTransient<InventoryService>();
        services.AddTransient<PurchasingService>();
        services.AddTransient<MarketingService>();
        services.AddTransient<DailyCloseService>();
        services.AddTransient<DashboardService>();
        services.AddTransient<NotificationService>();
        services.AddTransient<ReportService>();
        services.AddTransient<AdminService>();

        services.AddSingleton<IReportDataSource, SalesDataSource>();
        services.AddSingleton<IReportDataSource, PaymentsDataSource>();
        services.AddSingleton<IReportDataSource, AppointmentsDataSource>();
        services.AddSingleton<IReportDataSource, StaffEarningsDataSource>();
        services.AddSingleton<IReportDataSource, ClientsDataSource>();
        services.AddSingleton<IReportDataSource, InventoryDataSource>();
        services.AddSingleton<IReportDataSource, StockMovementsDataSource>();
        services.AddSingleton<IReportDataSource, ExpensesDataSource>();
        return services;
    }
}
