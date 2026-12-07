using System.Text.RegularExpressions;
using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Settings;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AetherSalon.Application.Services;

/// <summary>Replaces {Token} placeholders. Unknown tokens are left as-is so typos are visible.</summary>
public static partial class TemplateRenderer
{
    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex TokenRegex();

    public static string Render(string template, IReadOnlyDictionary<string, string?> values) =>
        TokenRegex().Replace(template ?? "", m => values.TryGetValue(m.Groups[1].Value, out var v) ? v ?? "" : m.Value);

    public static Dictionary<string, string?> ForAppointment(Appointment a, BusinessSettings s) => new()
    {
        ["BusinessName"] = s.BusinessName,
        ["ClientFirstName"] = a.Client?.FirstName ?? a.GuestName,
        ["ClientName"] = a.ClientDisplayName,
        ["Date"] = a.Start.ToString("ddd d MMM"),
        ["Time"] = a.Start.ToString("h:mm tt"),
        ["Staff"] = string.Join(" & ", a.Items.Select(i => i.Staff?.FirstName).Where(n => n is not null).Distinct()),
        ["Services"] = string.Join(", ", a.Items.Select(i => i.Service?.Name).Where(n => n is not null)),
        ["Service"] = a.Items.FirstOrDefault()?.Service?.Name,
        ["Deposit"] = s.FormatMoney(a.DepositAmount)
    };
}

public class NotificationService
{
    private readonly IAppDbContextFactory _factory;
    private readonly IEnumerable<IMessageSender> _senders;
    private readonly ISettingsService _settings;
    private readonly IClock _clock;
    private readonly ILogger<NotificationService> _log;

    public NotificationService(IAppDbContextFactory factory, IEnumerable<IMessageSender> senders, ISettingsService settings, IClock clock, ILogger<NotificationService> log)
    {
        _factory = factory;
        _senders = senders;
        _settings = settings;
        _clock = clock;
        _log = log;
    }

    public async Task<bool> SendAsync(MessageChannel channel, string to, string subject, string body, Guid? clientId, Guid? appointmentId, string purpose, CancellationToken ct = default)
    {
        var sender = _senders.FirstOrDefault(s => s.Channel == channel) ?? _senders.FirstOrDefault();
        var log = new MessageLog
        {
            Channel = channel, To = to, Subject = subject, Body = body, ClientId = clientId,
            AppointmentId = appointmentId, Purpose = purpose
        };
        if (sender is null)
        {
            log.Status = MessageStatus.Failed;
            log.Error = "No message provider configured";
        }
        else
        {
            try
            {
                var (ok, error) = await sender.SendAsync(to, subject, body, ct);
                log.Status = ok ? MessageStatus.Sent : MessageStatus.Failed;
                log.Error = error;
                log.SentAtUtc = ok ? _clock.UtcNow : null;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Message send failed");
                log.Status = MessageStatus.Failed;
                log.Error = ex.Message;
            }
        }

        await using var db = _factory.Create();
        db.Messages.Add(log);
        await db.SaveChangesAsync(ct);
        return log.Status == MessageStatus.Sent;
    }

    public async Task<bool> SendConfirmationAsync(Guid appointmentId, CancellationToken ct = default)
    {
        var appt = await LoadAppointmentAsync(appointmentId, ct);
        if (appt?.Client is null) return false;
        var body = TemplateRenderer.Render(_settings.Current.ConfirmationTemplate, TemplateRenderer.ForAppointment(appt, _settings.Current));
        return await SendToClientAsync(appt.Client, "Appointment confirmation", body, appt.Id, "Confirmation", ct);
    }

    /// <summary>Sends reminders for appointments starting within the reminder window. Safe to call repeatedly.</summary>
    public async Task<int> SendDueRemindersAsync(CancellationToken ct = default)
    {
        var s = _settings.Current;
        var now = _clock.Now;
        var until = now.AddHours(s.ReminderHoursBefore);
        List<Appointment> due;
        await using (var db = _factory.Create())
        {
            due = await db.Appointments.AsNoTracking()
                .Where(a => !a.IsDeleted && a.ReminderSentAtUtc == null && a.Start > now && a.Start <= until
                            && (a.Status == AppointmentStatus.Booked || a.Status == AppointmentStatus.Confirmed) && a.ClientId != null)
                .Include(a => a.Client).Include(a => a.Items).ThenInclude(i => i.Service).Include(a => a.Items).ThenInclude(i => i.Staff)
                .AsSplitQuery().ToListAsync(ct);
        }

        var sent = 0;
        foreach (var appt in due)
        {
            var body = TemplateRenderer.Render(s.ReminderTemplate, TemplateRenderer.ForAppointment(appt, s));
            if (await SendToClientAsync(appt.Client!, "Appointment reminder", body, appt.Id, "Reminder", ct)) sent++;
            await using var db = _factory.Create();
            var tracked = await db.Appointments.FirstAsync(a => a.Id == appt.Id, ct);
            tracked.ReminderSentAtUtc = _clock.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        return sent;
    }

    /// <summary>Clients who are overdue for their usual visit and haven't booked.</summary>
    public async Task<List<Client>> GetRebookCandidatesAsync(int overdueDays = 14, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var today = _clock.Today;
        var clients = await db.Clients.AsNoTracking().Where(c => !c.IsDeleted && c.MarketingOptIn && c.LastVisit != null && c.VisitCount >= 2).ToListAsync(ct);
        var withFuture = (await db.Appointments.AsNoTracking().Where(a => a.Start >= today && a.ClientId != null && !a.IsDeleted)
            .Select(a => a.ClientId!.Value).ToListAsync(ct)).ToHashSet();
        return clients.Where(c => !withFuture.Contains(c.Id) && c.FirstVisit is not null && c.VisitCount > 1)
            .Where(c =>
            {
                var avgGap = (c.LastVisit!.Value - c.FirstVisit!.Value).TotalDays / Math.Max(1, c.VisitCount - 1);
                return (today - c.LastVisit.Value).TotalDays > Math.Max(21, avgGap) + overdueDays;
            })
            .OrderByDescending(c => c.LifetimeSpend).ToList();
    }

    public async Task<bool> SendToClientAsync(Client client, string subject, string body, Guid? appointmentId, string purpose, CancellationToken ct = default)
    {
        var to = client.PreferredChannel == MessageChannel.Email ? client.Email : client.Phone;
        if (string.IsNullOrWhiteSpace(to)) return false;
        return await SendAsync(client.PreferredChannel, to, subject, body, client.Id, appointmentId, purpose, ct);
    }

    /// <summary>A wa.me deep link the front desk can open to share a receipt or confirmation manually.</summary>
    public static string WhatsAppLink(string phone, string message)
    {
        var digits = new string(phone.Where(char.IsDigit).ToArray());
        return $"https://wa.me/{digits}?text={Uri.EscapeDataString(message)}";
    }

    private async Task<Appointment?> LoadAppointmentAsync(Guid id, CancellationToken ct)
    {
        await using var db = _factory.Create();
        return await db.Appointments.AsNoTracking().Include(a => a.Client)
            .Include(a => a.Items).ThenInclude(i => i.Service).Include(a => a.Items).ThenInclude(i => i.Staff)
            .AsSplitQuery().FirstOrDefaultAsync(a => a.Id == id, ct);
    }
}
