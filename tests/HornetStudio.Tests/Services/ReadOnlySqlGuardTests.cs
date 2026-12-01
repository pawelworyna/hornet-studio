using FluentAssertions;
using HornetStudio.Core.Domain.Enums;
using HornetStudio.Core.Services;

namespace HornetStudio.Tests.Services;

public class ReadOnlySqlGuardTests
{
    [Theory]
    [InlineData("SELECT * FROM users")]
    [InlineData("  -- header comment\nSELECT id, name FROM orders WHERE status = 'DELETE';")]
    [InlineData("/* INSERT comment */ WITH active AS (SELECT * FROM users) SELECT * FROM active;")]
    [InlineData("EXPLAIN SELECT * FROM users")]
    [InlineData("SHOW TABLES")]
    [InlineData("DESCRIBE users")]
    [InlineData("PRAGMA table_info(users)")]
    [InlineData("VALUES (1, 'ok')")]
    public void Validate_ReadOnlyQueries_AreAllowed(string sql)
    {
        var result = ReadOnlySqlGuard.Validate(sql, ConnectionType.PostgreSql);
        result.IsAllowed.Should().BeTrue($"'{sql}' should be allowed in read-only mode");
    }

    [Theory]
    [InlineData("INSERT INTO users (name) VALUES ('a')")]
    [InlineData("UPDATE users SET name = 'b' WHERE id = 1")]
    [InlineData("DELETE FROM users")]
    [InlineData("DROP TABLE users")]
    [InlineData("ALTER TABLE users ADD COLUMN age INT")]
    [InlineData("TRUNCATE TABLE users")]
    [InlineData("CREATE TABLE evil (id INT)")]
    [InlineData("PRAGMA journal_mode = WAL")]
    [InlineData("WITH deleted AS (DELETE FROM users RETURNING *) SELECT * FROM deleted")]
    [InlineData("SELECT 1; DROP TABLE users;")]
    [InlineData("EXPLAIN ANALYZE DELETE FROM users")]
    public void Validate_MutatingQueries_AreBlocked(string sql)
    {
        var result = ReadOnlySqlGuard.Validate(sql, ConnectionType.PostgreSql);
        result.IsAllowed.Should().BeFalse($"'{sql}' must be blocked in read-only mode");
        result.Reason.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("db.users.find().limit(10)", true)]
    [InlineData("db.users.aggregate([])", true)]
    [InlineData("db.users.insertOne({\"a\": 1})", false)]
    [InlineData("db.users.deleteMany({})", false)]
    [InlineData("db.users.drop()", false)]
    public void Validate_MongoDbCommands_EnforcesReadOnly(string command, bool expectedAllowed)
    {
        var result = ReadOnlySqlGuard.Validate(command, ConnectionType.MongoDb);
        result.IsAllowed.Should().Be(expectedAllowed);
    }

    [Theory]
    [InlineData("GET user:1", true)]
    [InlineData("HGETALL session:abc", true)]
    [InlineData("KEYS *", true)]
    [InlineData("INFO server", true)]
    [InlineData("SET user:1 foo", false)]
    [InlineData("DEL user:1", false)]
    [InlineData("FLUSHALL", false)]
    public void Validate_RedisCommands_EnforcesReadOnly(string command, bool expectedAllowed)
    {
        var result = ReadOnlySqlGuard.Validate(command, ConnectionType.Redis);
        result.IsAllowed.Should().Be(expectedAllowed);
    }
}
