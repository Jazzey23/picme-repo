using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Picme.Data;

public static class DatabaseConnectionHelper
{
    public const string SchemaName = "picme";
    public const string MigrationsHistoryTable = "__EFMigrationsHistory";

    public static string GetRuntimeConnectionString(IConfiguration configuration)
    {
        string? sourceName = null;
        var raw = configuration.GetConnectionString("DefaultConnection");
        if (!string.IsNullOrWhiteSpace(raw))
        {
            sourceName = "ConnectionStrings:DefaultConnection";
        }
        else
        {
            raw = configuration["DATABASE_URL"];
            if (!string.IsNullOrWhiteSpace(raw))
                sourceName = "DATABASE_URL";
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException(
                "Missing PostgreSQL connection string. Set 'ConnectionStrings:DefaultConnection' " +
                "(via `dotnet user-secrets set \"ConnectionStrings:DefaultConnection\" \"<supabase-connection-string>\"` locally) " +
                "or set 'ConnectionStrings__DefaultConnection' / 'DATABASE_URL' in your environment variables.");
        }

        return NormalizeConnectionString(raw, isMigrationConnection: false, sourceName);
    }

    public static string GetMigrationsConnectionString(IConfiguration configuration)
    {
        string? sourceName = null;
        var raw = configuration.GetConnectionString("MigrationsConnection");
        if (!string.IsNullOrWhiteSpace(raw))
        {
            sourceName = "ConnectionStrings:MigrationsConnection";
        }
        else
        {
            raw = configuration["DATABASE_MIGRATIONS_URL"];
            if (!string.IsNullOrWhiteSpace(raw))
                sourceName = "DATABASE_MIGRATIONS_URL";
        }

        if (string.IsNullOrWhiteSpace(raw))
            return GetRuntimeConnectionString(configuration);

        return NormalizeConnectionString(raw, isMigrationConnection: true, sourceName);
    }

    public static string NormalizeConnectionString(string raw, bool isMigrationConnection, string? sourceName = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("Connection string cannot be empty.", nameof(raw));

        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '"' && trimmed[^1] == '"') ||
             (trimmed[0] == '\'' && trimmed[^1] == '\'')))
        {
            trimmed = trimmed[1..^1].Trim();
        }

        NpgsqlConnectionStringBuilder builder;
        bool sslExplicitlyConfigured;

        if (trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            builder = ParsePostgresUri(trimmed, sourceName, out sslExplicitlyConfigured);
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

    private static NpgsqlConnectionStringBuilder ParsePostgresUri(
        string uriString,
        string? sourceName,
        out bool sslExplicitlyConfigured)
    {
        var schemeEnd = uriString.IndexOf("://", StringComparison.Ordinal);
        var remainder = schemeEnd >= 0 ? uriString[(schemeEnd + 3)..] : uriString;
        if (string.IsNullOrWhiteSpace(remainder))
        {
            throw CreateInvalidUriException(sourceName, hostIfSafe: null, "Connection URI has no host.");
        }

        string? userInfo;
        string host;
        int port;
        string database;
        string? queryString;

        if (Uri.TryCreate(uriString, UriKind.Absolute, out var uri) &&
            string.IsNullOrEmpty(uri.Fragment) &&
            !string.IsNullOrWhiteSpace(uri.Host) &&
            !(string.IsNullOrEmpty(uri.UserInfo) && uri.AbsolutePath.Contains('@')) &&
            !(string.IsNullOrEmpty(uri.UserInfo) && uri.Query.Contains('@') &&
              (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/")))
        {
            userInfo = string.IsNullOrEmpty(uri.UserInfo) ? null : uri.UserInfo;
            host = uri.HostNameType == UriHostNameType.IPv6 ? uri.DnsSafeHost : uri.Host;
            port = uri.Port > 0 ? uri.Port : 5432;
            database = UnescapeDataStringSafe(uri.AbsolutePath.TrimStart('/'));
            queryString = string.IsNullOrEmpty(uri.Query) ? null : uri.Query;
        }
        else
        {
            var atIndex = remainder.LastIndexOf('@');
            string hostAndRest;
            if (atIndex >= 0)
            {
                userInfo = remainder[..atIndex];
                hostAndRest = remainder[(atIndex + 1)..];
            }
            else
            {
                userInfo = null;
                hostAndRest = remainder;
            }

            var hasAtSeparator = atIndex >= 0;
            var queryIndex = hostAndRest.IndexOf('?');
            string pathAndHost;
            if (queryIndex >= 0)
            {
                pathAndHost = hostAndRest[..queryIndex];
                queryString = hostAndRest[queryIndex..];
            }
            else
            {
                pathAndHost = hostAndRest;
                queryString = null;
            }

            var slashIndex = pathAndHost.IndexOf('/');
            string hostPort;
            if (slashIndex >= 0)
            {
                hostPort = pathAndHost[..slashIndex];
                database = UnescapeDataStringSafe(pathAndHost[(slashIndex + 1)..]);
            }
            else
            {
                hostPort = pathAndHost;
                database = string.Empty;
            }

            (host, port) = ParseHostAndPort(hostPort, sourceName, hasAtSeparator);
        }

        if (string.IsNullOrWhiteSpace(host) || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw CreateInvalidUriException(
                sourceName,
                hostIfSafe: remainder.Contains('@') ? host : null,
                "Invalid database hostname.");
        }

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = port,
            Database = database
        };

        if (!string.IsNullOrEmpty(userInfo))
        {
            var colonIdx = userInfo.IndexOf(':');
            if (colonIdx >= 0)
            {
                builder.Username = UnescapeDataStringSafe(userInfo[..colonIdx]);
                builder.Password = UnescapeDataStringSafe(userInfo[(colonIdx + 1)..]);
            }
            else
            {
                builder.Username = UnescapeDataStringSafe(userInfo);
            }
        }

        sslExplicitlyConfigured = false;
        if (!string.IsNullOrEmpty(queryString))
        {
            var query = QueryHelpers.ParseQuery(queryString);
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

    private static (string Host, int Port) ParseHostAndPort(
        string hostPort,
        string? sourceName,
        bool hasAtSeparator)
    {
        if (string.IsNullOrWhiteSpace(hostPort))
        {
            throw CreateInvalidUriException(sourceName, hostIfSafe: null, "Database hostname is empty.");
        }

        if (hostPort.StartsWith('['))
        {
            var closeBracket = hostPort.IndexOf(']');
            if (closeBracket <= 1)
            {
                throw CreateInvalidUriException(
                    sourceName,
                    hostIfSafe: hasAtSeparator ? hostPort : null,
                    "Malformed IPv6 host in connection URI.");
            }

            var ipv6Host = hostPort[1..closeBracket];
            var rest = hostPort[(closeBracket + 1)..];
            if (string.IsNullOrEmpty(rest))
            {
                return (ipv6Host, 5432);
            }

            if (rest.StartsWith(':') &&
                int.TryParse(rest[1..], out var ipv6Port) &&
                ipv6Port is >= 1 and <= 65535)
            {
                return (ipv6Host, ipv6Port);
            }

            throw CreateInvalidUriException(
                sourceName,
                hostIfSafe: hasAtSeparator ? ipv6Host : null,
                "Invalid port in connection URI.");
        }

        var colonIdx = hostPort.LastIndexOf(':');
        if (colonIdx >= 0)
        {
            var hostPart = hostPort[..colonIdx];
            var portPart = hostPort[(colonIdx + 1)..];
            if (!int.TryParse(portPart, out var parsedPort) || parsedPort is < 1 or > 65535)
            {
                throw CreateInvalidUriException(
                    sourceName,
                    hostIfSafe: hasAtSeparator ? hostPart : null,
                    "Invalid port in connection URI.");
            }

            return (hostPart, parsedPort);
        }

        return (hostPort, 5432);
    }

    private static string UnescapeDataStringSafe(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains('%'))
            return value;

        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private static InvalidOperationException CreateInvalidUriException(
        string? sourceName,
        string? hostIfSafe,
        string detail)
    {
        var sourceLabel = string.IsNullOrWhiteSpace(sourceName) ? "the PostgreSQL connection string" : $"'{sourceName}'";
        var hostSuffix = string.IsNullOrWhiteSpace(hostIfSafe) ? string.Empty : $" Parsed host: '{hostIfSafe}'.";
        return new InvalidOperationException(
            $"Invalid PostgreSQL connection URI in {sourceLabel}: {detail}{hostSuffix} " +
            "Check for unreplaced placeholders (e.g. '<region>', '<project-ref>'), extra whitespace, or a missing '@host'.");
    }

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
               string.Equals(host, "::1", StringComparison.Ordinal);
    }
}
