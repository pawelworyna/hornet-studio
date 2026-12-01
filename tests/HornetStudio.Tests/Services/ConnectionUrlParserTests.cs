using FluentAssertions;
using HornetStudio.Core.Domain.Enums;
using HornetStudio.Core.Services;

namespace HornetStudio.Tests.Services;

public class ConnectionUrlParserTests
{
    [Theory]
    [InlineData("postgres://alice:s3cr3t@db.internal:5433/prod", ConnectionType.PostgreSql, "db.internal", 5433, "prod", "alice", "s3cr3t")]
    [InlineData("postgresql://user@localhost/app_db", ConnectionType.PostgreSql, "localhost", null, "app_db", "user", null)]
    [InlineData("mysql://root:pass%40word@127.0.0.1:3307/shop", ConnectionType.MySql, "127.0.0.1", 3307, "shop", "root", "pass@word")]
    [InlineData("mariadb://admin:pw@maria.local/billing", ConnectionType.MariaDB, "maria.local", null, "billing", "admin", "pw")]
    [InlineData("mssql://sa:Pass123@sql.local:1433/master", ConnectionType.SqlServer, "sql.local", 1433, "master", "sa", "Pass123")]
    [InlineData("mongodb://mongo:pw@mongo.local:27017/analytics", ConnectionType.MongoDb, "mongo.local", 27017, "analytics", "mongo", "pw")]
    [InlineData("redis://default:tok@cache.local:6379/2", ConnectionType.Redis, "cache.local", 6379, "2", "default", "tok")]
    [InlineData("clickhouse://default:pw@ch.local:8123/logs", ConnectionType.ClickHouse, "ch.local", 8123, "logs", "default", "pw")]
    [InlineData("oracle://scott:tiger@ora.local:1521/ORCL", ConnectionType.Oracle, "ora.local", 1521, "ORCL", "scott", "tiger")]
    [InlineData("cockroach://root@crdb.local:26257/defaultdb", ConnectionType.CockroachDb, "crdb.local", 26257, "defaultdb", "root", null)]
    [InlineData("redshift://admin:pw@rs.local:5439/dw", ConnectionType.Redshift, "rs.local", 5439, "dw", "admin", "pw")]
    [InlineData("pocketbase://pb.local:8090", ConnectionType.PocketBase, "pb.local", 8090, null, null, null)]
    [InlineData("firebase://proj.firebaseio.com/default", ConnectionType.Firebase, "proj.firebaseio.com", null, "default", null, null)]
    [InlineData("db2://db2user:pw@ibm.local:50000/SAMPLE", ConnectionType.Db2, "ibm.local", 50000, "SAMPLE", "db2user", "pw")]
    [InlineData("hana://SYSTEM:pw@hana.local:30015/HXE", ConnectionType.SapHana, "hana.local", 30015, "HXE", "SYSTEM", "pw")]
    public void Parse_StandardUri_ExtractsExpectedConnectionFields(
        string url,
        ConnectionType expectedType,
        string expectedHost,
        int? expectedPort,
        string? expectedDb,
        string? expectedUser,
        string? expectedPass)
    {
        var config = ConnectionUrlParser.Parse(url);

        config.ConnectionType.Should().Be(expectedType);
        config.Host.Should().Be(expectedHost);
        config.Port.Should().Be(expectedPort);
        config.DefaultDatabase.Should().Be(expectedDb);
        config.Username.Should().Be(expectedUser);
        config.Password.Should().Be(expectedPass);
        if (!string.IsNullOrEmpty(expectedPass))
        {
            config.Name.Should().NotContain(expectedPass);
        }
    }

    [Fact]
    public void Parse_SqliteAndDuckDbAndFirebirdPaths_DetectsCorrectEngine()
    {
        var sqliteMem = ConnectionUrlParser.Parse("sqlite://:memory:");
        sqliteMem.ConnectionType.Should().Be(ConnectionType.Sqlite);
        sqliteMem.DatabasePath.Should().Be(":memory:");

        var sqliteWin = ConnectionUrlParser.Parse("sqlite:///C:/temp/sample.db");
        sqliteWin.ConnectionType.Should().Be(ConnectionType.Sqlite);
        sqliteWin.DatabasePath.Should().Be("C:/temp/sample.db");

        var bareDuck = ConnectionUrlParser.Parse("data/events.duckdb");
        bareDuck.ConnectionType.Should().Be(ConnectionType.DuckDb);
        bareDuck.DatabasePath.Should().Be("data/events.duckdb");

        var bareFdb = ConnectionUrlParser.Parse("/var/lib/firebird/app.fdb");
        bareFdb.ConnectionType.Should().Be(ConnectionType.Firebird);

        var bareAccess = ConnectionUrlParser.Parse("C:\\db\\legacy.accdb");
        bareAccess.ConnectionType.Should().Be(ConnectionType.MsAccess);
    }

    [Fact]
    public void Parse_QueryFlagsAndSslSchemes_AppliesSecurityAndReadOnly()
    {
        var rediss = ConnectionUrlParser.Parse("rediss://user:secret@redis.host:6380/0?readonly=true");
        rediss.ConnectionType.Should().Be(ConnectionType.Redis);
        rediss.Ssl.Enabled.Should().BeTrue();
        rediss.ReadOnlyMode.Should().BeTrue();

        var pg = ConnectionUrlParser.Parse("postgres://pg.host/db?sslmode=require&read_only=1");
        pg.Ssl.Enabled.Should().BeTrue();
        pg.Ssl.RejectUnauthorized.Should().BeFalse();
        pg.ReadOnlyMode.Should().BeTrue();

        var srv = ConnectionUrlParser.Parse("mongodb+srv://user:pw@cluster.example.net/db");
        srv.ConnectionType.Should().Be(ConnectionType.MongoDb);
        srv.UseConnectionString.Should().BeTrue();
        srv.ConnectionString.Should().StartWith("mongodb+srv://");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("unknownscheme://host/db")]
    public void Parse_InvalidInput_ThrowsArgumentException(string url)
    {
        var act = () => ConnectionUrlParser.Parse(url);
        act.Should().Throw<ArgumentException>();
    }
}
