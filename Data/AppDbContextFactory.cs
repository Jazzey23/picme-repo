using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Picme.Data;

public sealed class AppDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var conn = Environment.GetEnvironmentVariable("DATABASE_MIGRATIONS_URL")
                   ?? Environment.GetEnvironmentVariable("DATABASE_URL")
                   ?? "Host=localhost;Port=5432;Database=picme;Username=postgres;Password=postgres";

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(
                DatabaseConnectionHelper.NormalizeConnectionString(conn, isMigrationConnection: true),
                npgsql => npgsql.MigrationsHistoryTable(
                    DatabaseConnectionHelper.MigrationsHistoryTable,
                    DatabaseConnectionHelper.SchemaName))
            .Options;

        return new AppDbContext(options);
    }
}
