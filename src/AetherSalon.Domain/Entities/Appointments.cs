using AetherSalon.Domain.Common;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Domain.Entities;

public class Appointment : BranchEntity
{
    public Guid? ClientId { get; set; }
    public Client? Client { get; set; }
    /// <summary>For walk-ins without a client profile.</summary>
    public string GuestName { get; set; } = "";
    public string GuestPhone { get; set; } = "";

    public AppointmentStatus Status { get; set; } = AppointmentStatus.Booked;
    public AppointmentSource Source { get; set; } = AppointmentSource.Phone;

    public DateTime Start { get; set; }
    public DateTime End { get; set; }

    public string Notes { get; set; } = "";
    public string CancellationReason { get; set; } = "";

    public decimal DepositAmount { get; set; }
    public decimal DepositPaid { get; set; }
    public PaymentMethod? DepositMethod { get; set; }
    public decimal NoShowFeeCharged { get; set; }

    public Guid? RecurringSeriesId { get; set; }
    public Guid? TicketId { get; set; }
    public Guid? BookedById { get; set; }

    public DateTime? ConfirmedAtUtc { get; set; }
    public DateTime? CheckedInAtUtc { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public DateTime? ReminderSentAtUtc { get; set; }

    public List<AppointmentItem> Items { get; set; } = new();

    public string ClientDisplayName => Client?.FullName ?? (string.IsNullOrWhiteSpace(GuestName) ? "Walk-in" : GuestName);
    public decimal TotalValue => Items.Sum(i => i.Price);

    public bool IsActive => Status is not (AppointmentStatus.Cancelled or AppointmentStatus.NoShow);

    public void RecalculateSpan()
    {
        if (Items.Count == 0) { End = Start; return; }
        Start = Items.Min(i => i.Start);
        End = Items.Max(i => i.End);
    }
}

/// <summary>One service within an appointment, performed by one staff member.</summary>
public class AppointmentItem : Entity
{
    public Guid AppointmentId { get; set; }
    public Appointment? Appointment { get; set; }
    public Guid ServiceId { get; set; }
    public Service? Service { get; set; }
    public Guid StaffId { get; set; }
    public Staff? Staff { get; set; }

    public DateTime Start { get; set; }
    public int DurationMinutes { get; set; }
    public int ProcessingOffsetMinutes { get; set; }
    public int ProcessingMinutes { get; set; }
    public decimal Price { get; set; }
    public int SortOrder { get; set; }

    public DateTime End => Start.AddMinutes(DurationMinutes);

    /// <summary>
    /// The intervals during which the staff member is physically busy. During processing
    /// time (e.g. colour developing) the stylist is free to start another client.
    /// </summary>
    public IEnumerable<(DateTime Start, DateTime End)> BusySegments()
    {
        if (ProcessingMinutes <= 0 || ProcessingOffsetMinutes <= 0 && ProcessingMinutes >= DurationMinutes)
        {
            yield return (Start, End);
            yield break;
        }
        var processingStart = Start.AddMinutes(ProcessingOffsetMinutes);
        var processingEnd = processingStart.AddMinutes(ProcessingMinutes);
        if (processingStart > Start) yield return (Start, processingStart);
        if (processingEnd < End) yield return (processingEnd, End);
    }
}

public class RecurringSeries : Entity
{
    public int IntervalWeeks { get; set; } = 4;
    public int Occurrences { get; set; } = 6;
    public DateTime FirstStart { get; set; }
    public string Description { get; set; } = "";
}

public class WaitlistEntry : BranchEntity
{
    public Guid? ClientId { get; set; }
    public Client? Client { get; set; }
    public string Name { get; set; } = "";
    public string Phone { get; set; } = "";
    public Guid? ServiceId { get; set; }
    public Service? Service { get; set; }
    public Guid? PreferredStaffId { get; set; }
    public int PartySize { get; set; } = 1;
    public DateTime AddedAt { get; set; } = DateTime.Now;
    /// <summary>For future-date waitlist ("call me if Saturday frees up").</summary>
    public DateTime? RequestedDate { get; set; }
    public WaitlistStatus Status { get; set; } = WaitlistStatus.Waiting;
    public string Notes { get; set; } = "";
    public DateTime? NotifiedAt { get; set; }
    public Guid? AppointmentId { get; set; }

    public string DisplayName => Client?.FullName ?? Name;
}
