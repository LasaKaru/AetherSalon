using AetherSalon.Domain.Common;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Domain.Entities;

public class Client : Entity
{
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Email { get; set; } = "";
    public DateTime? Birthday { get; set; }
    public Gender Gender { get; set; }
    public string? PhotoPath { get; set; }

    public Guid? PreferredStaffId { get; set; }
    public Staff? PreferredStaff { get; set; }

    public string Allergies { get; set; } = "";
    public string Preferences { get; set; } = "";
    public string Notes { get; set; } = "";
    /// <summary>Comma separated tags, e.g. "VIP, Curly hair, Sensitive scalp".</summary>
    public string Tags { get; set; } = "";
    public string ReferralSource { get; set; } = "";
    public bool MarketingOptIn { get; set; } = true;
    public MessageChannel PreferredChannel { get; set; } = MessageChannel.WhatsApp;

    /// <summary>Family / group bookings share a household.</summary>
    public Guid? HouseholdId { get; set; }
    public Household? Household { get; set; }

    // Denormalised stats, maintained on checkout for fast lists.
    public int VisitCount { get; set; }
    public decimal LifetimeSpend { get; set; }
    public DateTime? FirstVisit { get; set; }
    public DateTime? LastVisit { get; set; }
    public int NoShowCount { get; set; }
    public int LoyaltyPoints { get; set; }
    public decimal AccountBalance { get; set; }

    public List<ColorFormula> Formulas { get; set; } = new();
    public List<ClientPhoto> Photos { get; set; } = new();
    public List<ClientNote> NotesHistory { get; set; } = new();

    public string FullName => $"{FirstName} {LastName}".Trim();
    public string Initials => string.Concat(FullName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(p => char.ToUpperInvariant(p[0])));
}

public class Household : Entity
{
    public string Name { get; set; } = "";
    public List<Client> Members { get; set; } = new();
}

public class ClientNote : Entity
{
    public Guid ClientId { get; set; }
    public Guid? StaffId { get; set; }
    public string StaffName { get; set; } = "";
    public DateTime Date { get; set; } = DateTime.Now;
    public string Text { get; set; } = "";
    public bool IsAlert { get; set; }
}

/// <summary>Technical card: the exact colour recipe used on a visit.</summary>
public class ColorFormula : Entity
{
    public Guid ClientId { get; set; }
    public Guid? StaffId { get; set; }
    public string StaffName { get; set; } = "";
    public Guid? AppointmentId { get; set; }
    public DateTime Date { get; set; } = DateTime.Today;
    public string Title { get; set; } = "Colour";
    public string Developer { get; set; } = "";
    public int ProcessingMinutes { get; set; }
    public string Technique { get; set; } = "";
    public string Result { get; set; } = "";
    public List<ColorFormulaComponent> Components { get; set; } = new();

    public string Summary => string.Join(" + ", Components.Select(c => $"{c.Amount:0.#}{c.Unit} {c.Shade}"));
}

public class ColorFormulaComponent : Entity
{
    public Guid ColorFormulaId { get; set; }
    /// <summary>Optional link to a backbar product so the usage can be deducted from stock.</summary>
    public Guid? ProductId { get; set; }
    public string Shade { get; set; } = "";
    public decimal Amount { get; set; }
    public string Unit { get; set; } = "g";
}

public class ClientPhoto : Entity
{
    public Guid ClientId { get; set; }
    public PhotoKind Kind { get; set; } = PhotoKind.After;
    public string FilePath { get; set; } = "";
    public string Caption { get; set; } = "";
    public DateTime TakenOn { get; set; } = DateTime.Today;
    public Guid? AppointmentId { get; set; }
    /// <summary>Pairs a Before photo with its After photo.</summary>
    public Guid? PairId { get; set; }
}
