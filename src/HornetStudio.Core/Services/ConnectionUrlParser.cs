using HornetStudio.Core.Domain.Enums;
using HornetStudio.Core.Domain.Models;

namespace HornetStudio.Core.Services;

/// <summary>
/// Parses database connection URIs and local file paths into <see cref="ConnectionConfig"/> instances.
/// Never leaks credentials in generated display names or exception messages.
/// </summary>
public static class ConnectionUrlParser
{
    public static ConnectionConfig Parse(string urlOrPath, ConnectionType? explicitType = null)
    {
        if (string.IsNullOrWhiteSpace(urlOrPath))
            throw new ArgumentException("Connection URL or file path cannot be empty.", nameof(urlOrPath));

        var raw = urlOrPath.Trim();

        // Bare file path or :memory: (no URI scheme)
        if (!raw.Contains("://", StringComparison.Ordinal))
        {
            return ParseBarePath(raw, explicitType);
        }

        var schemeIdx = raw.IndexOf("://", StringComparison.Ordinal);
        var scheme = raw[..schemeIdx].ToLowerInvariant();
        var remainder = raw[(schemeIdx + 3)..];

        // File-backed URI schemes
        if (scheme is "sqlite" or "duckdb" or "msaccess" or "access")
        {
            var resolvedType = explicitType ?? scheme switch
            {
                "duckdb" => ConnectionType.DuckDb,
                "msaccess" or "access" => ConnectionType.MsAccess,
                _ => ConnectionType.Sqlite
            };
            return ParseFileScheme(raw, remainder, resolvedType);
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException($"Invalid connection URL for scheme '{scheme}'.", nameof(urlOrPath));
        }

        var connectionType = explicitType ?? MapScheme(scheme);
        var config = new ConnectionConfig
        {
            ConnectionType = connectionType,
            Host = string.IsNullOrWhiteSpace(uri.Host) ? "localhost" : uri.Host,
            Port = uri.Port > 0 ? uri.Port : null
        };

        var dbSegment = uri.AbsolutePath.TrimStart('/');
        if (!string.IsNullOrWhiteSpace(dbSegment))
        {
            if (connectionType == ConnectionType.Firebird &&
                (dbSegment.EndsWith(".fdb", StringComparison.OrdinalIgnoreCase) ||
                 dbSegment.EndsWith(".gdb", StringComparison.OrdinalIgnoreCase) ||
                 dbSegment.Contains(':')))
            {
                config.DatabasePath = NormalizeLocalPath(uri.AbsolutePath);
                config.DefaultDatabase = config.DatabasePath;
            }
            else
            {
                config.DefaultDatabase = Uri.UnescapeDataString(dbSegment);
            }
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var colonIdx = uri.UserInfo.IndexOf(':');
            if (colonIdx >= 0)
            {
                config.Username = Uri.UnescapeDataString(uri.UserInfo[..colonIdx]);
                config.Password = Uri.UnescapeDataString(uri.UserInfo[(colonIdx + 1)..]);
            }
            else
            {
                config.Username = Uri.UnescapeDataString(uri.UserInfo);
            }
        }

        if (scheme is "rediss" or "clickhouses")
        {
            config.Ssl.Enabled = true;
        }

        if (scheme == "mongodb+srv")
        {
            config.UseConnectionString = true;
            config.ConnectionString = raw;
        }

        ApplyQueryParameters(uri.Query, config);

        config.Name = string.IsNullOrWhiteSpace(config.DefaultDatabase)
            ? $"{config.ConnectionType}:{config.Host}"
            : $"{config.ConnectionType}:{config.Host}/{config.DefaultDatabase}";

        return config;
    }

    private static ConnectionConfig ParseBarePath(string raw, ConnectionType? explicitType)
    {
        if (explicitType.HasValue && !IsFileBackedEngine(explicitType.Value))
        {
            return new ConnectionConfig
            {
                Name = $"{explicitType.Value}:connection-string",
                ConnectionType = explicitType.Value,
                UseConnectionString = true,
                ConnectionString = raw
            };
        }

        var detectedType = explicitType ?? DetectFileType(raw);
        var label = raw == ":memory:" ? ":memory:" : Path.GetFileName(raw);
        if (string.IsNullOrWhiteSpace(label)) label = raw;

        return new ConnectionConfig
        {
            Name = $"{detectedType}:{label}",
            ConnectionType = detectedType,
            DatabasePath = raw,
            DefaultDatabase = raw
        };
    }

    private static ConnectionConfig ParseFileScheme(string fullRaw, string remainder, ConnectionType type)
    {
        var query = string.Empty;
        var qIdx = remainder.IndexOf('?');
        if (qIdx >= 0)
        {
            query = remainder[qIdx..];
            remainder = remainder[..qIdx];
        }

        var pathPart = NormalizeLocalPath(Uri.UnescapeDataString(remainder));
        if (string.IsNullOrWhiteSpace(pathPart))
        {
            throw new ArgumentException($"Missing database path in URL: '{fullRaw.Split('?')[0]}'.");
        }

        var label = pathPart == ":memory:" ? ":memory:" : Path.GetFileName(pathPart);
        if (string.IsNullOrWhiteSpace(label)) label = pathPart;

        var config = new ConnectionConfig
        {
            Name = $"{type}:{label}",
            ConnectionType = type,
            DatabasePath = pathPart,
            DefaultDatabase = pathPart
        };

        ApplyQueryParameters(query, config);
        return config;
    }

    private static string NormalizeLocalPath(string path)
    {
        if (path == ":memory:" || path == "/:memory:")
            return ":memory:";

        // Windows drive letter style from URI: /C:/foo/bar.db -> C:/foo/bar.db
        if (path.Length >= 3 && path[0] == '/' && char.IsLetter(path[1]) && path[2] == ':')
        {
            return path[1..];
        }

        return path;
    }

    private static ConnectionType MapScheme(string scheme) => scheme switch
    {
        "postgres" or "postgresql" => ConnectionType.PostgreSql,
        "supabase" => ConnectionType.Supabase,
        "cockroach" or "cockroachdb" => ConnectionType.CockroachDb,
        "redshift" => ConnectionType.Redshift,
        "mysql" => ConnectionType.MySql,
        "mariadb" => ConnectionType.MariaDB,
        "mssql" or "sqlserver" => ConnectionType.SqlServer,
        "mongodb" or "mongodb+srv" => ConnectionType.MongoDb,
        "redis" or "rediss" => ConnectionType.Redis,
        "clickhouse" or "clickhouses" => ConnectionType.ClickHouse,
        "oracle" => ConnectionType.Oracle,
        "firebird" => ConnectionType.Firebird,
        "pocketbase" => ConnectionType.PocketBase,
        "firebase" or "firestore" => ConnectionType.Firebase,
        "appwrite" => ConnectionType.Appwrite,
        "awsamplify" => ConnectionType.AwsAmplify,
        "db2" => ConnectionType.Db2,
        "hana" or "saphana" => ConnectionType.SapHana,
        "libsql" => ConnectionType.LibSql,
        _ => throw new ArgumentException($"Unsupported database URL scheme '{scheme}'.")
    };

    private static ConnectionType DetectFileType(string path)
    {
        if (path.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
            return ConnectionType.Sqlite;

        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".duckdb" => ConnectionType.DuckDb,
            ".fdb" or ".gdb" => ConnectionType.Firebird,
            ".accdb" or ".mdb" => ConnectionType.MsAccess,
            _ => ConnectionType.Sqlite
        };
    }

    private static bool IsFileBackedEngine(ConnectionType type) => type is
        ConnectionType.Sqlite or
        ConnectionType.DuckDb or
        ConnectionType.MsAccess or
        ConnectionType.Firebird;

    private static void ApplyQueryParameters(string query, ConnectionConfig config)
    {
        if (string.IsNullOrWhiteSpace(query)) return;

        var trimmed = query.TrimStart('?');
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? Uri.UnescapeDataString(pair[..eq]).ToLowerInvariant() : Uri.UnescapeDataString(pair).ToLowerInvariant();
            var val = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..]).ToLowerInvariant() : "true";

            switch (key)
            {
                case "ssl":
                case "tls":
                    config.Ssl.Enabled = IsTruthy(val);
                    break;
                case "sslmode":
                    if (val is "require" or "verify-ca" or "verify-full")
                    {
                        config.Ssl.Enabled = true;
                        config.Ssl.RejectUnauthorized = val != "require";
                    }
                    else if (val == "disable")
                    {
                        config.Ssl.Enabled = false;
                    }
                    break;
                case "rejectunauthorized":
                    config.Ssl.RejectUnauthorized = IsTruthy(val);
                    break;
                case "readonly":
                case "read_only":
                    config.ReadOnlyMode = IsTruthy(val);
                    break;
            }
        }
    }

    private static bool IsTruthy(string value) =>
        value is "1" or "true" or "yes" or "on";
}
