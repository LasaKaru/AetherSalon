namespace AetherSalon.Domain.Common;

/// <summary>
/// Base type for every persisted aggregate. Ids are GUIDs so records can be created
/// offline on any till/branch and merged later without key collisions.
/// </summary>
public abstract class Entity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Soft delete keeps history intact for reports and sync tombstones.</summary>
    public bool IsDeleted { get; set; }

    /// <summary>Incremented on every save; used for optimistic sync conflict resolution.</summary>
    public long Version { get; set; }
}

/// <summary>An entity that belongs to a specific branch (location).</summary>
public abstract class BranchEntity : Entity
{
    public Guid BranchId { get; set; }
}
