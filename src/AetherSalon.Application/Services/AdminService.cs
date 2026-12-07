using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Settings;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

/// <summary>Back-office administration: branch profile, business settings, roles and the audit trail.</summary>
public class AdminService
{
    private readonly IAppDbContextFactory _factory;
    private readonly ISessionContext _session;
    private readonly IAuditLogger _audit;
    private readonly ISettingsService _settings;

    public AdminService(IAppDbContextFactory factory, ISessionContext session, IAuditLogger audit, ISettingsService settings)
    {
        _factory = factory;
        _session = session;
        _audit = audit;
        _settings = settings;
    }

    private void Require(string permission)
    {
        if (!_session.Has(permission)) throw new PermissionDeniedException(permission);
    }

    public async Task<Branch?> GetCurrentBranchAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Branches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == _session.BranchId, ct)
               ?? await db.Branches.AsNoTracking().OrderByDescending(b => b.IsHeadOffice).FirstOrDefaultAsync(ct);
    }

    public async Task<List<Branch>> GetBranchesAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Branches.AsNoTracking().Where(b => !b.IsDeleted).OrderByDescending(b => b.IsHeadOffice).ThenBy(b => b.Name).ToListAsync(ct);
    }

    public async Task SaveBranchAsync(Branch branch, CancellationToken ct = default)
    {
        Require(Permissions.For(Permissions.Modules.Settings, Permissions.Actions.Edit));
        if (string.IsNullOrWhiteSpace(branch.Name)) throw new BusinessRuleException("The branch needs a name.");
        if (branch.ClosesAt <= branch.OpensAt) throw new BusinessRuleException("Closing time must be after opening time.");
        await using var db = _factory.Create();
        var existing = await db.Branches.FirstOrDefaultAsync(b => b.Id == branch.Id, ct);
        if (existing is null) db.Branches.Add(branch);
        else
        {
            existing.Name = branch.Name.Trim();
            existing.Code = string.IsNullOrWhiteSpace(branch.Code) ? existing.Code : branch.Code.Trim().ToUpperInvariant();
            existing.BusinessType = branch.BusinessType;
            existing.Address = branch.Address.Trim();
            existing.Phone = branch.Phone.Trim();
            existing.Email = branch.Email.Trim();
            existing.TaxNumber = branch.TaxNumber.Trim();
            existing.OpensAt = branch.OpensAt;
            existing.ClosesAt = branch.ClosesAt;
        }
        _audit.Log(db, "Branch.Saved", nameof(Branch), branch.Id, branch.Name);
        await db.SaveChangesAsync(ct);
    }

    public async Task SaveSettingsAsync(BusinessSettings settings, string summary, CancellationToken ct = default)
    {
        Require(Permissions.For(Permissions.Modules.Settings, Permissions.Actions.Edit));
        await _settings.SaveAsync(settings, ct);
        await using var db = _factory.Create();
        _audit.Log(db, "Settings.Saved", "Settings", null, summary);
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteRoleAsync(Guid roleId, CancellationToken ct = default)
    {
        Require(Permissions.SettingsRoles);
        await using var db = _factory.Create();
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Id == roleId, ct) ?? throw new BusinessRuleException("Role not found.");
        if (role.IsSystem) throw new BusinessRuleException("System roles can't be deleted.");
        var inUse = await db.Staff.CountAsync(s => s.RoleId == roleId && !s.IsDeleted, ct);
        if (inUse > 0) throw new BusinessRuleException($"{inUse} team member(s) still have this role. Move them to another role first.");
        role.IsDeleted = true;
        _audit.Log(db, "Role.Deleted", nameof(Role), role.Id, role.Name);
        await db.SaveChangesAsync(ct);
    }

    public async Task<Dictionary<Guid, int>> GetRoleUsageAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        return await db.Staff.Where(s => !s.IsDeleted).GroupBy(s => s.RoleId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
    }

    public async Task<List<AuditLog>> GetAuditLogAsync(DateTime fromUtc, DateTime toUtc, string? search, int take = 500, CancellationToken ct = default)
    {
        Require(Permissions.SettingsAuditLog);
        await using var db = _factory.Create();
        var q = db.AuditLogs.AsNoTracking().Where(a => a.TimestampUtc >= fromUtc && a.TimestampUtc < toUtc);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            q = q.Where(a => a.Action.Contains(s) || a.StaffName.Contains(s) || a.Details.Contains(s) || a.EntityType.Contains(s));
        }
        return await q.OrderByDescending(a => a.TimestampUtc).Take(take).ToListAsync(ct);
    }
}
