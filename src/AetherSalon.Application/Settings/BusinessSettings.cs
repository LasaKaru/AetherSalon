using System.Reflection;
using System.Text.Json;
using AetherSalon.Application.Abstractions;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Settings;

/// <summary>
/// Everything an owner can customise without a developer. Persisted as key/value rows so new
/// settings never need a schema migration.
/// </summary>
public class BusinessSettings
{
    // Identity
    public string BusinessName { get; set; } = "AetherSalon";
    public string Tagline { get; set; } = "Hair · Beauty · Spa";
    public string CurrencySymbol { get; set; } = "$";
    public string CurrencyCode { get; set; } = "USD";
    public string LogoPath { get; set; } = "";

    // Tax
    public decimal DefaultTaxRate { get; set; } = 0.08m;
    public bool PricesIncludeTax { get; set; }
    public string TaxLabel { get; set; } = "Tax";

    // Tips
    public TipDistributionMode TipMode { get; set; } = TipDistributionMode.ByServiceValue;
    public decimal TipPoolPercent { get; set; } = 0.10m;
    public List<decimal> TipPresets { get; set; } = new() { 0.10m, 0.15m, 0.20m };
    /// <summary>Tip % is calculated on the pre-tax total (true) or the full total (false).</summary>
    public bool TipOnPreTax { get; set; } = true;

    // Loyalty
    public bool LoyaltyEnabled { get; set; } = true;
    public decimal LoyaltyPointsPerCurrencyUnit { get; set; } = 1m;
    public decimal LoyaltyPointValue { get; set; } = 0.05m;
    public int LoyaltyMinimumRedeem { get; set; } = 100;
    public bool LoyaltyEarnOnRetail { get; set; } = true;
    public int LoyaltyBirthdayBonus { get; set; } = 100;

    // Booking
    public int CalendarSlotMinutes { get; set; } = 15;
    public bool AllowDoubleBooking { get; set; } = true;
    public decimal NoShowFeePercent { get; set; } = 0.50m;
    public int CancellationWindowHours { get; set; } = 24;
    public int ReminderHoursBefore { get; set; } = 24;
    public bool AutoSendReminders { get; set; } = true;

    // Receipts
    public int ReceiptWidthChars { get; set; } = 42;
    public string ReceiptHeader { get; set; } = "{BusinessName}\n{Tagline}\n{BranchAddress}\n{BranchPhone}";
    public string ReceiptFooter { get; set; } = "Thank you, {ClientFirstName}!\nRebook online any time.\nFollow us @aethersalon";
    public bool ReceiptShowStaff { get; set; } = true;
    public bool ReceiptShowLoyalty { get; set; } = true;
    public string PrinterName { get; set; } = "";

    // Messaging templates
    public string ConfirmationTemplate { get; set; } = "Hi {ClientFirstName}, you're booked at {BusinessName} on {Date} at {Time} with {Staff}. Reply C to confirm.";
    public string ReminderTemplate { get; set; } = "Reminder: {ClientFirstName}, see you {Date} at {Time} for {Services} with {Staff}. – {BusinessName}";
    public string RebookTemplate { get; set; } = "Hi {ClientFirstName}! It's been a while since your last {Service}. Shall we book you in? – {BusinessName}";
    public string ReceiptShareTemplate { get; set; } = "Thanks for visiting {BusinessName}! Your receipt {TicketNumber}: total {Total}.";

    // Appearance
    public string Theme { get; set; } = "Light";
    public string BrandColor { get; set; } = "#8B6FD6";
    public bool ReduceMotion { get; set; }
    public double UiScale { get; set; } = 1.0;

    // Cash
    public decimal DefaultOpeningFloat { get; set; } = 200m;
    public List<decimal> CashDenominations { get; set; } = new() { 100, 50, 20, 10, 5, 1, 0.25m, 0.10m, 0.05m, 0.01m };

    // Commission / payroll
    public string CommissionPeriod { get; set; } = "Monthly";

    // Sync
    public bool SyncEnabled { get; set; }
    public string SyncEndpoint { get; set; } = "";
    public int SyncIntervalSeconds { get; set; } = 60;

    public string FormatMoney(decimal value) =>
        value < 0 ? $"-{CurrencySymbol}{Math.Abs(value):N2}" : $"{CurrencySymbol}{value:N2}";
}

public interface ISettingsService
{
    BusinessSettings Current { get; }
    event EventHandler<BusinessSettings>? Changed;
    Task<BusinessSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(BusinessSettings settings, CancellationToken ct = default);
}

public sealed class SettingsService : ISettingsService
{
    private static readonly PropertyInfo[] Props = typeof(BusinessSettings).GetProperties()
        .Where(p => p.CanRead && p.CanWrite).ToArray();

    private readonly IAppDbContextFactory _factory;

    public SettingsService(IAppDbContextFactory factory) => _factory = factory;

    public BusinessSettings Current { get; private set; } = new();
    public event EventHandler<BusinessSettings>? Changed;

    public async Task<BusinessSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var rows = await db.Settings.AsNoTracking().ToListAsync(ct);
        var map = rows.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.First().Value);
        var settings = new BusinessSettings();
        foreach (var p in Props)
        {
            if (!map.TryGetValue(p.Name, out var json)) continue;
            try { p.SetValue(settings, JsonSerializer.Deserialize(json, p.PropertyType)); }
            catch (JsonException) { /* keep default for unreadable values */ }
        }
        Current = settings;
        return settings;
    }

    public async Task SaveAsync(BusinessSettings settings, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var rows = await db.Settings.ToListAsync(ct);
        foreach (var p in Props)
        {
            var json = JsonSerializer.Serialize(p.GetValue(settings), p.PropertyType);
            var row = rows.FirstOrDefault(r => r.Key == p.Name);
            if (row is null) db.Settings.Add(new AppSetting { Key = p.Name, Value = json });
            else if (row.Value != json) { row.Value = json; row.UpdatedAtUtc = DateTime.UtcNow; }
        }
        await db.SaveChangesAsync(ct);
        Current = settings;
        Changed?.Invoke(this, settings);
    }
}
