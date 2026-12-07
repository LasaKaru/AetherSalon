using System.IO;
using System.Windows;
using System.Windows.Threading;
using AetherSalon.Application;
using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Services;
using AetherSalon.Application.Settings;
using AetherSalon.Desktop.Services;
using AetherSalon.Desktop.ViewModels;
using AetherSalon.Infrastructure;
using AetherSalon.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AetherSalon.Desktop;

public partial class App : System.Windows.Application
{
    private IHost? _host;
    private CancellationTokenSource? _housekeeping;

    public static new App Current => (App)System.Windows.Application.Current;
    public IServiceProvider Services => _host!.Services;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;

        _host = Host.CreateDefaultBuilder(e.Args)
            .UseContentRoot(AppContext.BaseDirectory)
            .ConfigureAppConfiguration(c => c.AddJsonFile(UserConfigPath, optional: true, reloadOnChange: false))
            .ConfigureServices((ctx, services) =>
            {
                services.AddAetherApplication();
                services.AddAetherInfrastructure(ctx.Configuration);
                services.AddSingleton<IBiometricAuthenticator, WindowsHelloAuthenticator>();

                services.AddSingleton<ThemeService>();
                services.AddSingleton<ToastService>();
                services.AddSingleton<DialogService>();
                services.AddSingleton<UiContext>();
                services.AddSingleton<ReceiptService>();

                services.AddSingleton<LoginViewModel>();
                services.AddSingleton<ShellViewModel>();
                services.AddSingleton<INavigator>(sp => sp.GetRequiredService<ShellViewModel>());
                services.AddSingleton<MainWindow>();

                services.AddTransient<ClientPickerViewModel>();
                services.AddTransient<AppointmentEditorViewModel>();
                services.AddTransient<WalkInViewModel>();

                services.AddTransient<DashboardViewModel>();
                services.AddTransient<CalendarViewModel>();
                services.AddTransient<CheckoutViewModel>();
                services.AddTransient<ClientsViewModel>();
                services.AddTransient<StaffViewModel>();
                services.AddTransient<ServicesViewModel>();
                services.AddTransient<InventoryViewModel>();
                services.AddTransient<PurchasingViewModel>();
                services.AddTransient<MarketingViewModel>();
                services.AddTransient<ReportsViewModel>();
                services.AddTransient<CashUpViewModel>();
                services.AddTransient<SettingsViewModel>();
            })
            .Build();

        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();

        try
        {
            await InitializeAsync();
            window.CompleteStartup();
        }
        catch (Exception ex)
        {
            _host.Services.GetRequiredService<ILogger<App>>().LogCritical(ex, "Startup failed");
            MessageBox.Show($"AetherSalon couldn't open its database.\n\n{ex.Message}", "AetherSalon", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>Per-machine overrides (database provider, sync endpoint) saved from Settings.</summary>
    public static string UserConfigPath => Path.Combine(Path.GetDirectoryName(DatabaseOptions.DefaultSqlitePath())!, "appsettings.user.json");

    private async Task InitializeAsync()
    {
        var sp = _host!.Services;
        var dbOptions = sp.GetRequiredService<DatabaseOptions>();
        var factory = sp.GetRequiredService<AppDbContextFactory>();
        var hasher = sp.GetRequiredService<IPinHasher>();

        await Task.Run(async () =>
        {
            await using var db = factory.CreateConcrete();
            await DbSeeder.InitializeAsync(db, hasher, dbOptions.SeedDemoData, DateTime.Now);
        });

        var settings = sp.GetRequiredService<ISettingsService>();
        var current = await settings.LoadAsync();
        Formatting.Settings = current;
        sp.GetRequiredService<ThemeService>().Apply(current);

        await _host.StartAsync();
        await sp.GetRequiredService<ShellViewModel>().StartAsync();

        _housekeeping = new CancellationTokenSource();
        _ = RunHousekeepingAsync(_housekeeping.Token);
    }

    /// <summary>Background chores: appointment reminders and membership renewals, every 5 minutes.</summary>
    private async Task RunHousekeepingAsync(CancellationToken ct)
    {
        var sp = _host!.Services;
        var log = sp.GetRequiredService<ILogger<App>>();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
                if (sp.GetRequiredService<ISettingsService>().Current.AutoSendReminders)
                {
                    var sent = await sp.GetRequiredService<NotificationService>().SendDueRemindersAsync(ct);
                    if (sent > 0) log.LogInformation("Sent {Count} appointment reminders", sent);
                }
                await sp.GetRequiredService<MarketingService>().RunMembershipRenewalsAsync(ct);
                await Task.Delay(TimeSpan.FromMinutes(4), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { log.LogWarning(ex, "Housekeeping run failed"); }
        }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        var msg = e.Exception is BusinessRuleException br ? br.Message : "Unexpected error: " + e.Exception.Message;
        _host?.Services.GetService<ILogger<App>>()?.LogError(e.Exception, "Unhandled UI exception");
        _host?.Services.GetService<ToastService>()?.Show(msg, e.Exception is BusinessRuleException ? ToastKind.Warning : ToastKind.Error);
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        _housekeeping?.Cancel();
        if (_host is not null)
        {
            try { await _host.StopAsync(TimeSpan.FromSeconds(3)); } catch { /* shutting down */ }
            _host.Dispose();
        }
        base.OnExit(e);
    }
}
