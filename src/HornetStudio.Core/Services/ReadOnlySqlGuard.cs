using System.Text;
using System.Text.RegularExpressions;
using HornetStudio.Core.Domain.Enums;

namespace HornetStudio.Core.Services;

public sealed record ReadOnlyValidationResult(bool IsAllowed, string? Reason = null);

/// <summary>
/// Validates queries and commands against read-only safety constraints before execution.
/// </summary>
public static partial class ReadOnlySqlGuard
{
    private static readonly HashSet<string> AllowedSqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT",
        "EXPLAIN",
        "SHOW",
        "DESCRIBE",
        "DESC",
        "VALUES"
    };

    private static readonly HashSet<string> MutatingCteKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT",
        "UPDATE",
        "DELETE",
        "MERGE",
        "REPLACE",
        "DROP",
        "ALTER",
        "CREATE",
        "TRUNCATE"
    };

    private static readonly HashSet<string> AllowedRedisCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "PING", "ECHO", "INFO", "DBSIZE", "KEYS", "SCAN", "TYPE", "TTL", "PTTL",
        "EXISTS", "GET", "MGET", "STRLEN", "GETRANGE",
        "HGET", "HGETALL", "HKEYS", "HVALS", "HLEN", "HMGET", "HEXISTS",
        "LRANGE", "LLEN", "LINDEX",
        "SMEMBERS", "SCARD", "SISMEMBER",
        "ZRANGE", "ZREVRANGE", "ZCARD", "ZSCORE", "ZRANK",
        "TIME", "SELECT"
    };

    private static readonly string[] BlockedMongoMethods =
    [
        "insertOne", "insertMany", "insert",
        "updateOne", "updateMany", "update", "replaceOne",
        "deleteOne", "deleteMany", "remove",
        "drop", "dropDatabase", "createCollection",
        "createIndex", "dropIndex", "bulkWrite",
        "findOneAndUpdate", "findOneAndDelete", "findOneAndReplace",
        "renameCollection"
    ];

    public static ReadOnlyValidationResult Validate(string? query, ConnectionType connectionType = ConnectionType.PostgreSql)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new ReadOnlyValidationResult(true);

        if (connectionType == ConnectionType.MongoDb)
            return ValidateMongo(query);

        if (connectionType == ConnectionType.Redis)
            return ValidateRedis(query);

        return ValidateSql(query);
    }

    private static ReadOnlyValidationResult ValidateMongo(string query)
    {
        var stripped = StripCStyleCommentsAndStrings(query);
        foreach (var method in BlockedMongoMethods)
        {
            if (Regex.IsMatch(stripped, $@"\.\s*{Regex.Escape(method)}\s*\(", RegexOptions.IgnoreCase))
            {
                return new ReadOnlyValidationResult(false, $"MongoDB command '.{method}(...)' is blocked in read-only mode.");
            }
        }
        return new ReadOnlyValidationResult(true);
    }

    private static ReadOnlyValidationResult ValidateRedis(string query)
    {
        var lines = query.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var rawLine in lines)
        {
            if (rawLine.StartsWith('#') || rawLine.StartsWith("//"))
                continue;

            var parts = rawLine.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;

            var cmd = parts[0].ToUpperInvariant();
            if (cmd == "CONFIG" && parts.Length > 1 && parts[1].Equals("GET", StringComparison.OrdinalIgnoreCase))
                continue;
            if (cmd == "CLIENT" && parts.Length > 1 && parts[1].Equals("LIST", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!AllowedRedisCommands.Contains(cmd))
            {
                return new ReadOnlyValidationResult(false, $"Redis command '{cmd}' is blocked in read-only mode.");
            }
        }
        return new ReadOnlyValidationResult(true);
    }

    private static ReadOnlyValidationResult ValidateSql(string sql)
    {
        var sanitized = StripSqlCommentsAndLiterals(sql);
        var statements = sanitized.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var statement in statements)
        {
            if (string.IsNullOrWhiteSpace(statement))
                continue;

            var tokens = TokenizeWords(statement);
            if (tokens.Count == 0)
                continue;

            var leading = tokens[0].ToUpperInvariant();

            if (leading == "PRAGMA")
            {
                if (statement.Contains('='))
                {
                    return new ReadOnlyValidationResult(false, "Mutating PRAGMA assignment is blocked in read-only mode.");
                }
                continue;
            }

            if (leading == "WITH")
            {
                for (int i = 1; i < tokens.Count; i++)
                {
                    if (MutatingCteKeywords.Contains(tokens[i]))
                    {
                        return new ReadOnlyValidationResult(false, $"SQL statement containing '{tokens[i].ToUpperInvariant()}' inside CTE is blocked in read-only mode.");
                    }
                }
                continue;
            }

            if (leading == "EXPLAIN")
            {
                for (int i = 1; i < tokens.Count; i++)
                {
                    if (MutatingCteKeywords.Contains(tokens[i]))
                    {
                        return new ReadOnlyValidationResult(false, $"EXPLAIN on mutating '{tokens[i].ToUpperInvariant()}' statement is blocked in read-only mode.");
                    }
                }
                continue;
            }

            if (!AllowedSqlKeywords.Contains(leading))
            {
                return new ReadOnlyValidationResult(false, $"SQL statement '{leading}' is blocked in read-only mode.");
            }
        }

        return new ReadOnlyValidationResult(true);
    }

    /// <summary>
    /// Strips SQL comments (-- and /* */) and single/double/backtick-quoted literals/identifiers,
    /// replacing their contents with spaces while preserving ';' statement boundaries.
    /// </summary>
    private static string StripSqlCommentsAndLiterals(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        int i = 0;
        int len = sql.Length;

        while (i < len)
        {
            char c = sql[i];

            // Line comment --
            if (c == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                i += 2;
                while (i < len && sql[i] != '\n') i++;
                sb.Append(' ');
                continue;
            }

            // Block comment /* ... */
            if (c == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(sql[i] == '*' && sql[i + 1] == '/')) i++;
                i = Math.Min(i + 2, len);
                sb.Append(' ');
                continue;
            }

            // Quoted string / identifier ('...', "...", `...`)
            if (c is '\'' or '"' or '`')
            {
                char quote = c;
                i++;
                while (i < len)
                {
                    if (sql[i] == quote)
                    {
                        if (i + 1 < len && sql[i + 1] == quote)
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    if (quote == '\'' && sql[i] == '\\' && i + 1 < len)
                    {
                        i += 2;
                        continue;
                    }
                    i++;
                }
                sb.Append(' ');
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static string StripCStyleCommentsAndStrings(string input)
    {
        var sb = new StringBuilder(input.Length);
        int i = 0;
        int len = input.Length;

        while (i < len)
        {
            char c = input[i];
            if (c == '/' && i + 1 < len && input[i + 1] == '/')
            {
                i += 2;
                while (i < len && input[i] != '\n') i++;
                sb.Append(' ');
                continue;
            }
            if (c == '/' && i + 1 < len && input[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(input[i] == '*' && input[i + 1] == '/')) i++;
                i = Math.Min(i + 2, len);
                sb.Append(' ');
                continue;
            }
            if (c is '\'' or '"')
            {
                char quote = c;
                i++;
                while (i < len)
                {
                    if (input[i] == '\\' && i + 1 < len)
                    {
                        i += 2;
                        continue;
                    }
                    if (input[i] == quote)
                    {
                        i++;
                        break;
                    }
                    i++;
                }
                sb.Append(' ');
                continue;
            }
            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static List<string> TokenizeWords(string statement)
    {
        var tokens = new List<string>();
        foreach (Match m in WordRegex().Matches(statement))
        {
            tokens.Add(m.Value);
        }
        return tokens;
    }

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex WordRegex();
}
