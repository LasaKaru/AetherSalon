using System.Security.Cryptography;
using AetherSalon.Application.Abstractions;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Application.Services;

public sealed class Pbkdf2PinHasher : IPinHasher
{
    private const int Iterations = 120_000;

    public (string Hash, string Salt) Hash(string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
    }

    public bool Verify(string pin, string hash, string salt)
    {
        if (string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(salt)) return false;
        var computed = Rfc2898DeriveBytes.Pbkdf2(pin, Convert.FromBase64String(salt), Iterations, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(computed, Convert.FromBase64String(hash));
    }
}

public sealed class AuditLogger : IAuditLogger
{
    private readonly ISessionContext _session;
    private readonly IClock _clock;

    public AuditLogger(ISessionContext session, IClock clock)
    {
        _session = session;
        _clock = clock;
    }

    public void Log(IAppDbContext db, string action, string entityType, Guid? entityId, string details = "")
    {
        db.AuditLogs.Add(new AuditLog
        {
            TimestampUtc = _clock.UtcNow,
            StaffId = _session.CurrentStaff?.Id,
            StaffName = _session.CurrentStaff?.FullName ?? "System",
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            Details = details
        });
    }
}

public sealed record LoginResult(bool Success, string? Error, Staff? Staff = null, Role? Role = null);

public sealed record LoginTile(Guid StaffId, string Name, string Title, string Initials, string Color, string? PhotoPath, bool Biometric);

public class AuthService
{
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(2);

    private readonly IAppDbContextFactory _factory;
    private readonly IPinHasher _hasher;
    private readonly ISessionContext _session;
    private readonly IAuditLogger _audit;
    private readonly IClock _clock;
    private readonly IBiometricAuthenticator? _biometric;

    public AuthService(IAppDbContextFactory factory, IPinHasher hasher, ISessionContext session, IAuditLogger audit, IClock clock,
        IBiometricAuthenticator? biometric = null)
    {
        _factory = factory;
        _hasher = hasher;
        _session = session;
        _audit = audit;
        _clock = clock;
        _biometric = biometric;
    }

    public async Task<IReadOnlyList<LoginTile>> GetLoginTilesAsync(CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var staff = await db.Staff.AsNoTracking().Where(s => s.IsActive && !s.IsDeleted)
            .Include(s => s.Role).ToListAsync(ct);
        return staff.OrderBy(s => s.SortOrder).ThenBy(s => s.FirstName)
            .Select(s => new LoginTile(s.Id, s.FullName, s.Title, s.Initials, s.Color, s.PhotoPath, s.BiometricEnabled))
            .ToList();
    }

    public async Task<LoginResult> LoginWithPinAsync(Guid staffId, string pin, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var staff = await db.Staff.Include(s => s.Role).FirstOrDefaultAsync(s => s.Id == staffId && s.IsActive, ct);
        if (staff is null || staff.Role is null) return new(false, "Unknown staff member.");

        if (staff.LockedUntilUtc is { } locked && locked > _clock.UtcNow)
            return new(false, $"Too many attempts. Try again in {Math.Ceiling((locked - _clock.UtcNow).TotalSeconds)}s.");

        if (!_hasher.Verify(pin, staff.PinHash, staff.PinSalt))
        {
            staff.FailedLoginCount++;
            if (staff.FailedLoginCount >= MaxFailedAttempts)
            {
                staff.LockedUntilUtc = _clock.UtcNow.Add(LockoutDuration);
                staff.FailedLoginCount = 0;
            }
            _audit.Log(db, "Login.Failed", nameof(Staff), staff.Id);
            await db.SaveChangesAsync(ct);
            return new(false, "Incorrect PIN.");
        }

        return await CompleteLoginAsync(db, staff, "PIN", ct);
    }

    public async Task<LoginResult> LoginWithBiometricAsync(Guid staffId, CancellationToken ct = default)
    {
        if (_biometric is null || !await _biometric.IsAvailableAsync()) return new(false, "Biometric sign-in isn't available on this device.");
        await using var db = _factory.Create();
        var staff = await db.Staff.Include(s => s.Role).FirstOrDefaultAsync(s => s.Id == staffId && s.IsActive, ct);
        if (staff is null || staff.Role is null || !staff.BiometricEnabled) return new(false, "Biometric sign-in isn't enabled for this user.");
        if (!await _biometric.VerifyAsync($"Sign in as {staff.FullName}")) return new(false, "Verification cancelled.");
        return await CompleteLoginAsync(db, staff, "Biometric", ct);
    }

    private async Task<LoginResult> CompleteLoginAsync(IAppDbContext db, Staff staff, string method, CancellationToken ct)
    {
        staff.FailedLoginCount = 0;
        staff.LockedUntilUtc = null;
        _session.SignIn(staff, staff.Role!);
        _audit.Log(db, "Login", nameof(Staff), staff.Id, method);
        await db.SaveChangesAsync(ct);
        return new(true, null, staff, staff.Role);
    }

    /// <summary>Manager override: verifies another user's PIN has a permission without switching user.</summary>
    public async Task<bool> VerifyOverrideAsync(string pin, string permission, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var candidates = await db.Staff.AsNoTracking().Include(s => s.Role).Where(s => s.IsActive).ToListAsync(ct);
        return candidates.Any(s => s.Role is not null && s.Role.Has(permission) && _hasher.Verify(pin, s.PinHash, s.PinSalt));
    }

    public async Task ChangePinAsync(Guid staffId, string newPin, CancellationToken ct = default)
    {
        if (newPin.Length is < 4 or > 8 || !newPin.All(char.IsDigit))
            throw new BusinessRuleException("PIN must be 4–8 digits.");
        await using var db = _factory.Create();
        var staff = await db.Staff.FirstAsync(s => s.Id == staffId, ct);
        (staff.PinHash, staff.PinSalt) = _hasher.Hash(newPin);
        _audit.Log(db, "Pin.Changed", nameof(Staff), staffId);
        await db.SaveChangesAsync(ct);
    }

    public void Logout() => _session.SignOut();

    public void Demand(string permission)
    {
        if (!_session.Has(permission)) throw new PermissionDeniedException(permission);
    }
}
