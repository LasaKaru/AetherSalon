using AetherSalon.Application.Abstractions;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Security;
using AetherSalon.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Tests;

/// <summary>Settings administration: roles, branch profile, audit trail and backups.</summary>
public class AdminTests
{
    [Fact]
    public async Task Roles_cannot_be_deleted_while_system_or_in_use()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Ava");
        var admin = host.Admin();
        var staff = host.Staff();
        var roles = await staff.GetRolesAsync();
        var usage = await admin.GetRoleUsageAsync();

        var system = roles.First(r => r.IsSystem);
        await Assert.ThrowsAsync<BusinessRuleException>(() => admin.DeleteRoleAsync(system.Id));

        var inUse = roles.First(r => !r.IsSystem && usage.GetValueOrDefault(r.Id) > 0);
        var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => admin.DeleteRoleAsync(inUse.Id));
        Assert.Contains("still have this role", ex.Message);

        var temp = new Role { Name = "Weekend junior", Permissions = { Permissions.For(Permissions.Modules.Calendar, Permissions.Actions.View) } };
        await staff.SaveRoleAsync(temp);
        await admin.DeleteRoleAsync(temp.Id);
        Assert.DoesNotContain(await staff.GetRolesAsync(), r => r.Id == temp.Id);
    }

    [Fact]
    public async Task Audit_log_requires_permission_and_records_settings_changes()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Sofia");
        await Assert.ThrowsAsync<PermissionDeniedException>(() => host.Admin().GetAuditLogAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1), null));

        await host.LoginAsAsync("Ava");
        var admin = host.Admin();
        var s = host.Settings.Current;
        s.TaxLabel = "VAT";
        await admin.SaveSettingsAsync(s, "TaxLabel");
        Assert.Equal("VAT", (await host.Settings.LoadAsync()).TaxLabel);

        var log = await admin.GetAuditLogAsync(host.Clock.UtcNow.AddDays(-1), host.Clock.UtcNow.AddDays(1), "Settings.Saved");
        Assert.Contains(log, a => a.Action == "Settings.Saved" && a.Details == "TaxLabel" && a.StaffName.StartsWith("Ava"));
    }

    [Fact]
    public async Task Branch_hours_are_validated_and_saved()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Ava");
        var admin = host.Admin();
        var branch = (await admin.GetCurrentBranchAsync())!;

        branch.OpensAt = new TimeSpan(18, 0, 0);
        branch.ClosesAt = new TimeSpan(9, 0, 0);
        await Assert.ThrowsAsync<BusinessRuleException>(() => admin.SaveBranchAsync(branch));

        branch.OpensAt = new TimeSpan(8, 30, 0);
        branch.ClosesAt = new TimeSpan(20, 0, 0);
        branch.Phone = "+1 555 0100";
        await admin.SaveBranchAsync(branch);
        var saved = (await admin.GetCurrentBranchAsync())!;
        Assert.Equal(new TimeSpan(8, 30, 0), saved.OpensAt);
        Assert.Equal("+1 555 0100", saved.Phone);
    }

    [Fact]
    public async Task Sqlite_backup_is_a_complete_readable_copy()
    {
        await using var host = await TestHost.CreateAsync();
        var target = Path.Combine(Path.GetTempPath(), $"aether-backup-{Guid.NewGuid():N}.db");
        try
        {
            await new DatabaseMaintenance(host.Factory, new DatabaseOptions()).BackupSqliteAsync(target);
            Assert.True(File.Exists(target));

            await using var conn = new SqliteConnection($"Data Source={target};Pooling=False");
            await conn.OpenAsync();
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options);
            await using var live = host.Factory.CreateConcrete();
            Assert.Equal(await live.Staff.CountAsync(), await db.Staff.CountAsync());
            Assert.Equal(await live.Tickets.CountAsync(), await db.Tickets.CountAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(target)) File.Delete(target);
        }
    }
}

public class FileStorageTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_media_root_falls_back_to_the_default_folder(string? root)
    {
        // appsettings.json ships "Media": { "Root": null }, which IConfiguration reads as "".
        var storage = new AetherSalon.Infrastructure.Services.LocalFileStorage(root);
        Assert.EndsWith(Path.Combine("AetherSalon", "media"), storage.GetFullPath("").TrimEnd(Path.DirectorySeparatorChar));
    }
}
