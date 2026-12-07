using AetherSalon.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Infrastructure.Persistence;

public sealed class DatabaseOptions
{
    /// <summary>"Sqlite" (default, offline-first local file) or "SqlServer" (shared multi-terminal server).</summary>
    public string Provider { get; set; } = "Sqlite";
    public string ConnectionString { get; set; } = "";
    public bool SeedDemoData { get; set; } = true;

    public static string DefaultSqlitePath()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AetherSalon");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "aethersalon.db");
    }
}

public sealed class AppDbContextFactory : IAppDbContextFactory
{
    private readonly DbContextOptions<AppDbContext> _options;

    public AppDbContextFactory(DbContextOptions<AppDbContext> options) => _options = options;

    public static DbContextOptions<AppDbContext> BuildOptions(DatabaseOptions db)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>();
        if (db.Provider.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
        {
            builder.UseSqlServer(db.ConnectionString, o => o.EnableRetryOnFailure(3));
        }
        else
        {
            var cs = string.IsNullOrWhiteSpace(db.ConnectionString)
                ? $"Data Source={DatabaseOptions.DefaultSqlitePath()};Cache=Shared"
                : db.ConnectionString;
            builder.UseSqlite(cs);
        }
        builder.UseQueryTrackingBehavior(QueryTrackingBehavior.TrackAll);
        return builder.Options;
    }

    public IAppDbContext Create() => new AppDbContext(_options);

    public AppDbContext CreateConcrete() => new(_options);
}
