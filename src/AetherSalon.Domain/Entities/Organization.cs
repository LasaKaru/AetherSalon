using AetherSalon.Domain.Common;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Domain.Entities;

public class Branch : Entity
{
    public string Name { get; set; } = "";
    public string Code { get; set; } = "MAIN";
    public BusinessType BusinessType { get; set; } = BusinessType.HairSalon;
    public string Address { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Email { get; set; } = "";
    public string TaxNumber { get; set; } = "";
    public string TimeZoneId { get; set; } = TimeZoneInfo.Local.Id;
    public TimeSpan OpensAt { get; set; } = new(9, 0, 0);
    public TimeSpan ClosesAt { get; set; } = new(19, 0, 0);
    public bool IsHeadOffice { get; set; }
}

/// <summary>Key/value business settings (receipt template, loyalty rates, theme, ...).</summary>
public class AppSetting : Entity
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public class AuditLog : Entity
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public Guid? StaffId { get; set; }
    public string StaffName { get; set; } = "";
    public string Action { get; set; } = "";
    public string EntityType { get; set; } = "";
    public Guid? EntityId { get; set; }
    public string Details { get; set; } = "";
    public string Machine { get; set; } = Environment.MachineName;
}

public class Expense : BranchEntity
{
    public DateTime Date { get; set; } = DateTime.Today;
    public string Category { get; set; } = "General";
    public string Description { get; set; } = "";
    public decimal Amount { get; set; }
    public PaymentMethod PaidWith { get; set; } = PaymentMethod.Cash;
    public Guid? StaffId { get; set; }
    public string Reference { get; set; } = "";
}

/// <summary>End-of-day reconciliation of the till.</summary>
public class DailyClose : BranchEntity
{
    public DateTime BusinessDate { get; set; } = DateTime.Today;
    public decimal OpeningFloat { get; set; }
    public decimal CashSales { get; set; }
    public decimal CashExpenses { get; set; }
    public decimal CashDrops { get; set; }
    public decimal ExpectedCash { get; set; }
    public decimal CountedCash { get; set; }
    public decimal Variance { get; set; }
    public decimal CardTotal { get; set; }
    public decimal WalletTotal { get; set; }
    public decimal OtherTotal { get; set; }
    public decimal GrossSales { get; set; }
    public decimal TipsTotal { get; set; }
    public int TicketCount { get; set; }
    /// <summary>JSON map of denomination → count, e.g. {"50":3,"20":10}.</summary>
    public string DenominationsJson { get; set; } = "{}";
    public string Notes { get; set; } = "";
    public Guid ClosedById { get; set; }
    public DateTime ClosedAtUtc { get; set; } = DateTime.UtcNow;
}

public class SavedReport : Entity
{
    public string Name { get; set; } = "";
    public string Category { get; set; } = "Custom";
    public string DefinitionJson { get; set; } = "{}";
    public bool IsBuiltIn { get; set; }
    public Guid? OwnerStaffId { get; set; }
}

/// <summary>Offline-first change journal. Every local write lands here until it is pushed to HQ.</summary>
public class SyncOutboxEntry
{
    public long Id { get; set; }
    public string EntityType { get; set; } = "";
    public Guid EntityId { get; set; }
    public SyncOperation Operation { get; set; }
    public string PayloadJson { get; set; } = "";
    public long EntityVersion { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? SentAtUtc { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}

public class MessageLog : Entity
{
    public MessageChannel Channel { get; set; }
    public string To { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public MessageStatus Status { get; set; } = MessageStatus.Queued;
    public Guid? ClientId { get; set; }
    public Guid? AppointmentId { get; set; }
    public string Purpose { get; set; } = "";
    public DateTime? SentAtUtc { get; set; }
    public string? Error { get; set; }
}
