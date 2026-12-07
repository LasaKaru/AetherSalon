using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Infrastructure.Persistence;

/// <summary>Connection testing and local backups for the Settings → Data screen.</summary>
public sealed class DatabaseMaintenance
{
    private readonly AppDbContextFactory _factory;

    public DatabaseMaintenance(AppDbContextFactory factory, DatabaseOptions current)
    {
        _factory = factory;
        Current = current;
    }

    /// <summary>The options the app started with (changes apply after a restart).</summary>
    public DatabaseOptions Current { get; }

    public bool IsSqlite => !Current.Provider.Equals("SqlServer", StringComparison.OrdinalIgnoreCase);

    public string Describe()
    {
        if (!IsSqlite) return "SQL Server · " + MaskPassword(Current.ConnectionString);
        return "SQLite · " + (string.IsNullOrWhiteSpace(Current.ConnectionString) ? DatabaseOptions.DefaultSqlitePath() : Current.ConnectionString);
    }

    /// <summary>Opens a connection with the given options; returns null on success or the error message.</summary>
    public static async Task<string?> TestConnectionAsync(DatabaseOptions options, CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await using var db = new AppDbContext(AppDbContextFactory.BuildOptions(options));
            return await db.Database.CanConnectAsync(timeout.Token) ? null : "The server was reached but the database could not be opened.";
        }
        catch (Exception ex)
        {
            return ex.GetBaseException().Message;
        }
    }

    /// <summary>Writes a consistent, compacted copy of the live SQLite database (safe while the app is running).</summary>
    public async Task BackupSqliteAsync(string targetPath, CancellationToken ct = default)
    {
        if (!IsSqlite) throw new InvalidOperationException("Backups from the app are only available for the local SQLite database. Use SQL Server's own backup tools.");
        if (File.Exists(targetPath)) File.Delete(targetPath);
        await using var db = _factory.CreateConcrete();
        var escaped = targetPath.Replace("'", "''");
        await db.Database.ExecuteSqlRawAsync($"VACUUM INTO '{escaped}'", ct);
    }

    private static string MaskPassword(string cs) =>
        System.Text.RegularExpressions.Regex.Replace(cs ?? "", @"(?i)(password|pwd)\s*=\s*[^;]*", "$1=•••••");
}
