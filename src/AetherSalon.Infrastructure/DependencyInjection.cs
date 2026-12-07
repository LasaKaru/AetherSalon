using AetherSalon.Application.Abstractions;
using AetherSalon.Domain.Enums;
using AetherSalon.Infrastructure.Export;
using AetherSalon.Infrastructure.Persistence;
using AetherSalon.Infrastructure.Services;
using AetherSalon.Infrastructure.Sync;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AetherSalon.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddAetherInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        var dbOptions = config.GetSection("Database").Get<DatabaseOptions>() ?? new DatabaseOptions();
        services.AddSingleton(dbOptions);
        services.AddSingleton(AppDbContextFactory.BuildOptions(dbOptions));
        services.AddSingleton<AppDbContextFactory>();
        services.AddSingleton<IAppDbContextFactory>(sp => sp.GetRequiredService<AppDbContextFactory>());
        services.AddSingleton<DatabaseMaintenance>();

        services.AddSingleton<IFileStorage>(_ => new LocalFileStorage(config["Media:Root"]));

        // Messaging: webhook gateway if configured, otherwise log-only senders so the app always works.
        var messaging = config.GetSection("Messaging").Get<MessagingOptions>() ?? new MessagingOptions();
        services.AddSingleton(messaging);
        services.AddHttpClient("messaging");
        foreach (var channel in Enum.GetValues<MessageChannel>())
        {
            var ch = channel;
            services.AddSingleton<IMessageSender>(sp => string.IsNullOrWhiteSpace(messaging.WebhookUrl)
                ? new LoggingMessageSender(sp.GetRequiredService<ILogger<LoggingMessageSender>>(), ch)
                : new WebhookMessageSender(sp.GetRequiredService<IHttpClientFactory>().CreateClient("messaging"), messaging, ch));
        }

        services.AddSingleton<IReportExporter, ExcelReportExporter>();
        services.AddSingleton<IReportExporter, PdfReportExporter>();
        services.AddSingleton<IReportExporter, CsvReportExporter>();
        services.AddSingleton<InvoicePdfGenerator>();

        services.AddHttpClient<ISyncTransport, HttpSyncTransport>(c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton<SyncService>();
        services.AddSingleton<ISyncStatus>(sp => sp.GetRequiredService<SyncService>());
        services.AddHostedService(sp => sp.GetRequiredService<SyncService>());
        return services;
    }
}
