using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Picme.Data;

public static class DatabaseConnectionHelper
{
    public const string SchemaName = "picme";
    public const string MigrationsHistoryTable = "__EFMigrationsHistory";

    public static string GetRuntimeConnectionString(IConfiguration configuration)
    {
        var raw = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(raw))
            raw = configuration["DATABASE_URL"];

        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException(
                "Missing PostgreSQL connection string. Set 'ConnectionStrings:DefaultConnection' " +
                "(via `dotnet user-secrets set \"ConnectionStrings:DefaultConnection\" \"<supabase-connection-string>\"` locally) " +
                "or set 'ConnectionStrings__DefaultConnection' / 'DATABASE_URL' in your environment variables.");
        }

        return NormalizeConnectionString(raw, isMigrationConnection: false);
    }

    public static string GetMigrationsConnectionString(IConfiguration configuration)
    {
        var raw = configuration.GetConnectionString("MigrationsConnection");
        if (string.IsNullOrWhiteSpace(raw))
            raw = configuration["DATABASE_MIGRATIONS_URL"];

        if (string.IsNullOrWhiteSpace(raw))
            return GetRuntimeConnectionString(configuration);

        return NormalizeConnectionString(raw, isMigrationConnection: true);
    }

    public static string NormalizeConnectionString(string raw, bool isMigrationConnection)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("Connection string cannot be empty.", nameof(raw));

        var trimmed = raw.Trim();
        NpgsqlConnectionStringBuilder builder;
        bool sslExplicitlyConfigured;

        if (trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            builder = ParsePostgresUri(trimmed, out sslExplicitlyConfigured);
        }
        else
        {
            builder = new NpgsqlConnectionStringBuilder(trimmed);
            sslExplicitlyConfigured =
                trimmed.Contains("SSL Mode", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("SslMode", StringComparison.OrdinalIgnoreCase);
        }

        if (!sslExplicitlyConfigured && !IsLoopbackHost(builder.Host))
        {
            builder.SslMode = SslMode.Require;
        }

        if (!isMigrationConnection &&
            builder.Port == 6543 &&
            !string.IsNullOrEmpty(builder.Host) &&
            builder.Host.Contains(".supabase.", StringComparison.OrdinalIgnoreCase))
        {
            builder.MaxAutoPrepare = 0;
            builder.NoResetOnClose = true;
        }

        return builder.ConnectionString;
    }

    private static NpgsqlConnectionStringBuilder ParsePostgresUri(string uriString, out bool sslExplicitlyConfigured)
    {
        var uri = new Uri(uriString);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'))
        };

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var colonIdx = uri.UserInfo.IndexOf(':');
            if (colonIdx >= 0)
            {
                builder.Username = Uri.UnescapeDataString(uri.UserInfo[..colonIdx]);
                builder.Password = Uri.UnescapeDataString(uri.UserInfo[(colonIdx + 1)..]);
            }
            else
            {
                builder.Username = Uri.UnescapeDataString(uri.UserInfo);
            }
        }

        sslExplicitlyConfigured = false;
        if (!string.IsNullOrEmpty(uri.Query))
        {
            var query = QueryHelpers.ParseQuery(uri.Query);
            foreach (var kv in query)
            {
                var key = kv.Key.Trim().ToLowerInvariant();
                var val = kv.Value.FirstOrDefault()?.Trim();
                if (string.IsNullOrEmpty(val))
                    continue;

                switch (key)
                {
                    case "sslmode":
                        if (Enum.TryParse<SslMode>(val, ignoreCase: true, out var sslMode))
                        {
                            builder.SslMode = sslMode;
                            sslExplicitlyConfigured = true;
                        }
                        break;
                    case "pooling":
                        if (bool.TryParse(val, out var pooling))
                            builder.Pooling = pooling;
                        break;
                    case "commandtimeout":
                    case "command timeout":
                        if (int.TryParse(val, out var cmdTimeout))
                            builder.CommandTimeout = cmdTimeout;
                        break;
                    case "timeout":
                        if (int.TryParse(val, out var timeout))
                            builder.Timeout = timeout;
                        break;
                    case "pgbouncer":
                        if (bool.TryParse(val, out var pgbouncer) && pgbouncer)
                        {
                            builder.MaxAutoPrepare = 0;
                            builder.NoResetOnClose = true;
                        }
                        break;
                }
            }
        }

        return builder;
    }

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
               string.Equals(host, "::1", StringComparison.Ordinal);
    }
}
