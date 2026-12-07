using AetherSalon.Domain.Common;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;

namespace AetherSalon.Domain.Entities;

public class Staff : Entity
{
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Title { get; set; } = "Stylist";
    public string Phone { get; set; } = "";
    public string Email { get; set; } = "";
    public string? PhotoPath { get; set; }
    /// <summary>Calendar column / avatar colour (hex).</summary>
    public string Color { get; set; } = "#8B6FD6";

    public Guid RoleId { get; set; }
    public Role? Role { get; set; }

    public string PinHash { get; set; } = "";
    public string PinSalt { get; set; } = "";
    public int FailedLoginCount { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    public bool BiometricEnabled { get; set; }

    /// <summary>Appears as a column on the appointment book.</summary>
    public bool IsBookable { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
    public decimal HourlyRate { get; set; }

    public Guid? CommissionPlanId { get; set; }
    public CommissionPlan? CommissionPlan { get; set; }

    public List<StaffWorkingHours> WorkingHours { get; set; } = new();
    public List<StaffServiceOverride> ServiceOverrides { get; set; } = new();

    public string FullName => string.IsNullOrWhiteSpace(DisplayName) ? $"{FirstName} {LastName}".Trim() : DisplayName;
    public string Initials => string.Concat(FullName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(p => char.ToUpperInvariant(p[0])));
}

public class StaffWorkingHours : Entity
{
    public Guid StaffId { get; set; }
    public DayOfWeek Day { get; set; }
    public TimeSpan Start { get; set; } = new(9, 0, 0);
    public TimeSpan End { get; set; } = new(18, 0, 0);
    public bool IsWorking { get; set; } = true;
}

public class StaffTimeOff : Entity
{
    public Guid StaffId { get; set; }
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public string Reason { get; set; } = "";
}

/// <summary>Per-staff price/duration (e.g. Senior stylists charge more, juniors take longer).</summary>
public class StaffServiceOverride : Entity
{
    public Guid StaffId { get; set; }
    public Guid ServiceId { get; set; }
    public decimal? Price { get; set; }
    public int? DurationMinutes { get; set; }
    public bool CanPerform { get; set; } = true;
}

public class TimeClockEntry : BranchEntity
{
    public Guid StaffId { get; set; }
    public DateTime ClockInUtc { get; set; }
    public DateTime? ClockOutUtc { get; set; }
    public int BreakMinutes { get; set; }
    public string Notes { get; set; } = "";

    public double HoursWorked => ClockOutUtc is null ? 0 : Math.Max(0, (ClockOutUtc.Value - ClockInUtc).TotalHours - BreakMinutes / 60.0);
}

public class CommissionPlan : Entity
{
    public string Name { get; set; } = "";
    /// <summary>Default % of net service revenue when no rule matches.</summary>
    public decimal DefaultServiceRate { get; set; } = 0.40m;
    /// <summary>Default % of net retail revenue when no rule matches.</summary>
    public decimal DefaultRetailRate { get; set; } = 0.10m;
    public TierMode TierMode { get; set; } = TierMode.None;
    /// <summary>Subtract the backbar product cost from the service basis before applying the rate.</summary>
    public bool DeductBackbarCost { get; set; }
    /// <summary>Commission on services redeemed from a package (paid on list price).</summary>
    public bool PayOnPackageRedemptions { get; set; } = true;

    public List<CommissionRule> Rules { get; set; } = new();
    public List<CommissionTier> Tiers { get; set; } = new();
}

public class CommissionRule : Entity
{
    public Guid CommissionPlanId { get; set; }
    public CommissionScope Scope { get; set; }
    /// <summary>ServiceId / ServiceCategoryId / ProductId depending on scope.</summary>
    public Guid? TargetId { get; set; }
    /// <summary>Brand name when <see cref="Scope"/> is ProductBrand.</summary>
    public string? TargetText { get; set; }
    public CommissionValueType ValueType { get; set; } = CommissionValueType.Percentage;
    /// <summary>Rate (0.45 = 45%) or fixed amount per unit.</summary>
    public decimal Value { get; set; }
}

public class CommissionTier : Entity
{
    public Guid CommissionPlanId { get; set; }
    public TierAppliesTo AppliesTo { get; set; } = TierAppliesTo.Services;
    /// <summary>Period-to-date sales at which this rate starts.</summary>
    public decimal Threshold { get; set; }
    public decimal Rate { get; set; }
}

public class CommissionEntry : BranchEntity
{
    public Guid StaffId { get; set; }
    public Guid TicketId { get; set; }
    public Guid? TicketLineId { get; set; }
    public DateTime Date { get; set; }
    public TicketLineType LineType { get; set; }
    public string Description { get; set; } = "";
    public decimal Basis { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount { get; set; }
    public Guid? PayoutId { get; set; }
}

public class TipAllocation : BranchEntity
{
    public Guid TicketId { get; set; }
    /// <summary>Null means the shared tip pool.</summary>
    public Guid? StaffId { get; set; }
    public DateTime Date { get; set; }
    public decimal Amount { get; set; }
    public Guid? PayoutId { get; set; }
}

public class Payout : BranchEntity
{
    public Guid StaffId { get; set; }
    public DateTime PeriodStart { get; set; }
    public DateTime PeriodEnd { get; set; }
    public decimal ServiceCommission { get; set; }
    public decimal RetailCommission { get; set; }
    public decimal TierTrueUp { get; set; }
    public decimal Tips { get; set; }
    public decimal PoolTips { get; set; }
    public double HoursWorked { get; set; }
    public decimal HourlyPay { get; set; }
    public decimal Adjustments { get; set; }
    public decimal Total { get; set; }
    public DateTime? PaidAtUtc { get; set; }
    public string Notes { get; set; } = "";
}
