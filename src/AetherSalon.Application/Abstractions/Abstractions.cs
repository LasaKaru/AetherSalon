using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;

namespace AetherSalon.Application.Abstractions;

public interface IClock
{
    DateTime Now { get; }
    DateTime UtcNow { get; }
    DateTime Today => Now.Date;
}

public sealed class SystemClock : IClock
{
    public DateTime Now => DateTime.Now;
    public DateTime UtcNow => DateTime.UtcNow;
}

/// <summary>Who is logged in on this till, and at which branch.</summary>
public interface ISessionContext
{
    Staff? CurrentStaff { get; }
    Role? CurrentRole { get; }
    Guid BranchId { get; }
    bool IsAuthenticated => CurrentStaff is not null;
    bool Has(string permission);
    event EventHandler? SessionChanged;
    void SignIn(Staff staff, Role role);
    void SignOut();
    void SetBranch(Guid branchId);
}

public sealed class SessionContext : ISessionContext
{
    public Staff? CurrentStaff { get; private set; }
    public Role? CurrentRole { get; private set; }
    public Guid BranchId { get; private set; }
    public event EventHandler? SessionChanged;

    public bool Has(string permission) => CurrentRole?.Has(permission) ?? false;

    public void SignIn(Staff staff, Role role)
    {
        CurrentStaff = staff;
        CurrentRole = role;
        SessionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SignOut()
    {
        CurrentStaff = null;
        CurrentRole = null;
        SessionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetBranch(Guid branchId) => BranchId = branchId;
}

public interface IAuditLogger
{
    void Log(IAppDbContext db, string action, string entityType, Guid? entityId, string details = "");
}

public interface IPinHasher
{
    (string Hash, string Salt) Hash(string pin);
    bool Verify(string pin, string hash, string salt);
}

/// <summary>Windows Hello / fingerprint reader integration lives in the desktop layer.</summary>
public interface IBiometricAuthenticator
{
    Task<bool> IsAvailableAsync();
    Task<bool> VerifyAsync(string reason);
}

public interface IMessageSender
{
    MessageChannel Channel { get; }
    Task<(bool Ok, string? Error)> SendAsync(string to, string subject, string body, CancellationToken ct = default);
}

public interface IFileStorage
{
    /// <summary>Copies a file into the app's media folder and returns the stored relative path.</summary>
    Task<string> SaveAsync(string sourcePath, string folder, CancellationToken ct = default);
    string GetFullPath(string storedPath);
}

/// <summary>Raised by services when a business rule blocks an operation; shown to the user verbatim.</summary>
public class BusinessRuleException : Exception
{
    public BusinessRuleException(string message) : base(message) { }
}

public class PermissionDeniedException : BusinessRuleException
{
    public PermissionDeniedException(string permission) : base($"You don't have permission to do this ({permission}).") { }
}
