using AetherSalon.Domain.Common;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Domain.Entities;

public class ServiceCategory : Entity
{
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#8B6FD6";
    public string Icon { get; set; } = "";
    public int SortOrder { get; set; }
}

public class Service : Entity
{
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public string Description { get; set; } = "";
    public Guid CategoryId { get; set; }
    public ServiceCategory? Category { get; set; }

    public decimal Price { get; set; }
    public decimal TaxRate { get; set; }

    /// <summary>Total chair time in minutes (including processing).</summary>
    public int DurationMinutes { get; set; } = 30;
    /// <summary>Minutes after start when processing (stylist free) begins, e.g. colour developing.</summary>
    public int ProcessingOffsetMinutes { get; set; }
    /// <summary>Minutes during which the stylist is free to take another client.</summary>
    public int ProcessingMinutes { get; set; }
    /// <summary>Clean-up buffer after the service.</summary>
    public int BufferMinutes { get; set; }

    /// <summary>Typical days until the client should come back (for rebooking prompts).</summary>
    public int RebookIntervalDays { get; set; } = 42;

    public bool IsAddOn { get; set; }
    public bool IsOnlineBookable { get; set; } = true;
    public bool RequiresDeposit { get; set; }
    public decimal DepositAmount { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
    public string Color { get; set; } = "";

    /// <summary>Backbar "recipe": products consumed every time the service is performed.</summary>
    public List<ServiceProductUsage> ProductUsages { get; set; } = new();
}

public class ServiceProductUsage : Entity
{
    public Guid ServiceId { get; set; }
    public Guid ProductId { get; set; }
    public Product? Product { get; set; }
    /// <summary>Quantity in the product's base unit (ml, g, pcs).</summary>
    public decimal Quantity { get; set; }
}

public class Promotion : Entity
{
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public DiscountType Type { get; set; } = DiscountType.Percentage;
    public decimal Value { get; set; }
    public bool AppliesToServices { get; set; } = true;
    public bool AppliesToRetail { get; set; } = true;
    public decimal MinimumSpend { get; set; }
    public DateTime? StartsOn { get; set; }
    public DateTime? EndsOn { get; set; }
    public int? MaxUses { get; set; }
    public int TimesUsed { get; set; }
    public bool IsActive { get; set; } = true;

    public bool IsValidOn(DateTime date) =>
        IsActive && (StartsOn is null || date.Date >= StartsOn.Value.Date) && (EndsOn is null || date.Date <= EndsOn.Value.Date)
        && (MaxUses is null || TimesUsed < MaxUses);
}
