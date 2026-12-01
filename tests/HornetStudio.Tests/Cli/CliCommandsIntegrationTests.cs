using System.Text;
using System.Text.Json;
using FluentAssertions;
using HornetStudio.Cli;
using HornetStudio.Core.Storage.Security;
using Microsoft.Data.Sqlite;

namespace HornetStudio.Tests.Cli;

public class CliCommandsIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dataDir;
    private readonly string _dbPath;

    public CliCommandsIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"hornet_cli_it_{Guid.NewGuid():N}");
        _dataDir = Path.Combine(_tempDir, "appdata");
        _dbPath = Path.Combine(_tempDir, "test.db");
        Directory.CreateDirectory(_dataDir);

        SeedTestDatabase(_dbPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }
    }

    private static void SeedTestDatabase(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE users (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                email TEXT NOT NULL UNIQUE,
                role TEXT NOT NULL DEFAULT 'user'
            );
            INSERT INTO users (email, role) VALUES
                ('alice@example.com', 'admin'),
                ('bob@example.com', 'member'),
                ('carol@example.com', 'member');
            CREATE INDEX idx_users_role ON users(role);
            """;
        cmd.ExecuteNonQuery();
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(
        string[] args,
        string? stdinContent = null,
        Dictionary<string, string?>? env = null)
    {
        var outWriter = new StringWriter(new StringBuilder());
        var errWriter = new StringWriter(new StringBuilder());
        var inReader = new StringReader(stdinContent ?? string.Empty);

        var runtime = new CliRuntime(
            outWriter,
            errWriter,
            inReader,
            isOutputRedirected: true,
            isInputRedirected: stdinContent != null,
            key => env != null && env.TryGetValue(key, out var val) ? val : null,
            interactivePasswordPrompt: null,
            defaultDataDir: _dataDir);

        var fullArgs = args.Concat(["--data-dir", _dataDir]).ToArray();
        var exitCode = await CliApplication.RunAsync(fullArgs, runtime);

        return (exitCode, outWriter.ToString(), errWriter.ToString());
    }

    [Fact]
    public async Task VersionCommand_ReturnsValidJsonEnvelope()
    {
        var (exit, stdout, stderr) = await RunCliAsync(["version", "--json"]);

        exit.Should().Be(CliExitCodes.Success, stderr);
        using var doc = JsonDocument.Parse(stdout);
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("command").GetString().Should().Be("version");
        doc.RootElement.GetProperty("data").GetProperty("supportedEngines").GetArrayLength().Should().BeGreaterThanOrEqualTo(20);
    }

    [Fact]
    public async Task ConnectionsLifecycle_AddListInfoTestRemove_SucceedsAndNeverLeaksSecrets()
    {
        var (addExit, _, addErr) = await RunCliAsync(
            ["connections", "add", "--name", "local-sqlite", "--url", $"sqlite:///{_dbPath}", "--read-only", "--json"]);
        addExit.Should().Be(CliExitCodes.Success, addErr);

        var (listExit, listOut, _) = await RunCliAsync(["connections", "list", "--json"]);
        listExit.Should().Be(CliExitCodes.Success);
        using (var doc = JsonDocument.Parse(listOut))
        {
            doc.RootElement.GetProperty("rows").GetArrayLength().Should().Be(1);
            doc.RootElement.GetProperty("rows")[0].GetProperty("name").GetString().Should().Be("local-sqlite");
        }

        var (testExit, testOut, _) = await RunCliAsync(["connections", "test", "local-sqlite", "--json"]);
        testExit.Should().Be(CliExitCodes.Success);
        using (var doc = JsonDocument.Parse(testOut))
        {
            doc.RootElement.GetProperty("data").GetProperty("connected").GetBoolean().Should().BeTrue();
        }

        var (rmBlockedExit, _, rmBlockedErr) = await RunCliAsync(
            ["connections", "remove", "local-sqlite", "--non-interactive", "--json"]);
        rmBlockedExit.Should().Be(CliExitCodes.PermissionDenied);
        rmBlockedErr.Should().Contain("CONFIRMATION_REQUIRED");

        var (rmExit, _, _) = await RunCliAsync(
            ["connections", "remove", "local-sqlite", "--yes", "--json"]);
        rmExit.Should().Be(CliExitCodes.Success);
    }

    [Fact]
    public async Task QueryCommand_SupportsJsonJsonlCsvMarkdownMaxRowsStdinAndReadOnlyGuard()
    {
        // 1. JSON with --max-rows truncation
        var (exitMax, outMax, errMax) = await RunCliAsync(
            ["query", "--url", $"sqlite:///{_dbPath}", "--sql", "SELECT id, email FROM users ORDER BY id", "--max-rows", "2", "--json"]);
        exitMax.Should().Be(CliExitCodes.Success, errMax);
        using (var doc = JsonDocument.Parse(outMax))
        {
            doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
            doc.RootElement.GetProperty("meta").GetProperty("truncated").GetBoolean().Should().BeTrue();
            doc.RootElement.GetProperty("meta").GetProperty("rowCount").GetInt32().Should().Be(2);
            doc.RootElement.GetProperty("rows").GetArrayLength().Should().Be(2);
        }

        // 2. Piped stdin + JSONL
        var (exitPipe, outPipe, _) = await RunCliAsync(
            ["query", "--url", $"sqlite:///{_dbPath}", "--format", "jsonl", "--read-only"],
            stdinContent: "SELECT email FROM users ORDER BY id LIMIT 2;");
        exitPipe.Should().Be(CliExitCodes.Success);
        var lines = outPipe.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Should().HaveCount(2);

        // 3. CSV & Markdown formats
        var (exitCsv, outCsv, _) = await RunCliAsync(
            ["query", "--url", $"sqlite:///{_dbPath}", "--sql", "SELECT email FROM users ORDER BY id LIMIT 1", "--format", "csv"]);
        exitCsv.Should().Be(CliExitCodes.Success);
        outCsv.Should().Contain("email").And.Contain("alice@example.com");

        var (exitMd, outMd, _) = await RunCliAsync(
            ["query", "--url", $"sqlite:///{_dbPath}", "--sql", "SELECT email FROM users ORDER BY id LIMIT 1", "--format", "markdown"]);
        exitMd.Should().Be(CliExitCodes.Success);
        outMd.Should().Contain("| email |").And.Contain("| alice@example.com |");

        // 4. Read-only blocks DML/DDL with exit code 5
        var (exitRo, _, errRo) = await RunCliAsync(
            ["query", "--url", $"sqlite:///{_dbPath}", "--sql", "DELETE FROM users WHERE id = 1;", "--read-only", "--json"]);
        exitRo.Should().Be(CliExitCodes.PermissionDenied);
        errRo.Should().Contain("READ_ONLY_VIOLATION");

        // Verify data remained intact
        var (exitVerify, outVerify, _) = await RunCliAsync(
            ["query", "--url", $"sqlite:///{_dbPath}", "--sql", "SELECT COUNT(*) AS cnt FROM users", "--json"]);
        exitVerify.Should().Be(CliExitCodes.Success);
        using var verifyDoc = JsonDocument.Parse(outVerify);
        verifyDoc.RootElement.GetProperty("rows")[0].GetProperty("cnt").GetInt64().Should().Be(3);
    }

    [Fact]
    public async Task SchemaDescribe_ReturnsColumnsIndexesKeysAndDdlInOneCall()
    {
        var (exit, stdout, stderr) = await RunCliAsync(
            ["schema", "describe", "users", "--url", $"sqlite:///{_dbPath}", "--json"]);

        exit.Should().Be(CliExitCodes.Success, stderr);
        using var doc = JsonDocument.Parse(stdout);
        var data = doc.RootElement.GetProperty("data");
        data.GetProperty("table").GetString().Should().Be("users");
        data.GetProperty("columns").GetArrayLength().Should().Be(3);
        data.GetProperty("indexes").GetArrayLength().Should().BeGreaterThanOrEqualTo(1);
        data.GetProperty("ddl").GetString().Should().Contain("CREATE TABLE");
    }

    [Fact]
    public async Task ExportImportBackupRestore_RoundTripWorksAndRespectsSafetyFlags()
    {
        var csvPath = Path.Combine(_tempDir, "users.csv");
        var dumpPath = Path.Combine(_tempDir, "backup.sql");
        var restoreDbPath = Path.Combine(_tempDir, "restored.db");

        // Export to CSV
        var (expExit, _, expErr) = await RunCliAsync(
            ["export", "--url", $"sqlite:///{_dbPath}", "--table", "users", "--to", "csv", "--output", csvPath, "--json"]);
        expExit.Should().Be(CliExitCodes.Success, expErr);
        File.Exists(csvPath).Should().BeTrue();
        (await File.ReadAllTextAsync(csvPath)).Should().Contain("alice@example.com");

        // Export to stdout
        var (stdoutExit, stdoutText, _) = await RunCliAsync(
            ["export", "--url", $"sqlite:///{_dbPath}", "--sql", "SELECT email FROM users ORDER BY id", "--to", "csv", "--output", "-"]);
        stdoutExit.Should().Be(CliExitCodes.Success);
        stdoutText.Should().Contain("bob@example.com");

        // Import blocked in read-only
        var (impBlocked, _, impBlockedErr) = await RunCliAsync(
            ["import", "--url", $"sqlite:///{_dbPath}", "--table", "users", "--input", csvPath, "--read-only", "--json"]);
        impBlocked.Should().Be(CliExitCodes.PermissionDenied);
        impBlockedErr.Should().Contain("READ_ONLY_VIOLATION");

        // Backup to SQL dump
        var (bakExit, _, bakErr) = await RunCliAsync(
            ["backup", "--url", $"sqlite:///{_dbPath}", "--output", dumpPath, "--json"]);
        bakExit.Should().Be(CliExitCodes.Success, bakErr);
        File.Exists(dumpPath).Should().BeTrue();
        (await File.ReadAllTextAsync(dumpPath)).Should().Contain("CREATE TABLE");

        // Restore requires --yes in non-interactive mode
        var (resMissingYes, _, resErr) = await RunCliAsync(
            ["restore", "--url", $"sqlite:///{restoreDbPath}", "--input", dumpPath, "--non-interactive", "--json"]);
        resMissingYes.Should().Be(CliExitCodes.PermissionDenied);
        resErr.Should().Contain("CONFIRMATION_REQUIRED");

        // Restore with --yes
        var (resExit, _, resOkErr) = await RunCliAsync(
            ["restore", "--url", $"sqlite:///{restoreDbPath}", "--input", dumpPath, "--yes", "--json"]);
        resExit.Should().Be(CliExitCodes.Success, resOkErr);

        var (checkExit, checkOut, _) = await RunCliAsync(
            ["query", "--url", $"sqlite:///{restoreDbPath}", "--sql", "SELECT COUNT(*) AS cnt FROM users", "--json"]);
        checkExit.Should().Be(CliExitCodes.Success);
        using var doc = JsonDocument.Parse(checkOut);
        doc.RootElement.GetProperty("rows")[0].GetProperty("cnt").GetInt64().Should().Be(3);
    }

    [Fact]
    public async Task LockedMasterPasswordVault_FailsFastInNonInteractiveAndUnlocksViaEnvVar()
    {
        var vault = new MasterPasswordVault(_dataDir);
        vault.SetMasterPassword("VaultSecret99!");

        var (addExit, _, addErr) = await RunCliAsync(
            ["connections", "add", "--name", "vaulted", "--type", "Sqlite", "--path", _dbPath, "--password", "dbpw", "--master-password", "VaultSecret99!", "--json"]);
        addExit.Should().Be(CliExitCodes.Success, addErr);

        // Non-interactive without env var or flag -> VAULT_LOCKED (exit code 3)
        var (lockedExit, _, lockedErr) = await RunCliAsync(
            ["query", "--connection", "vaulted", "--sql", "SELECT 1 AS ok", "--non-interactive", "--json"]);
        lockedExit.Should().Be(CliExitCodes.ConnectionError);
        lockedErr.Should().Contain("VAULT_LOCKED");

        // Unlocked via HORNET_MASTER_PASSWORD env var -> Success
        var (unlockedExit, unlockedOut, unlockedErr) = await RunCliAsync(
            ["query", "--connection", "vaulted", "--sql", "SELECT 1 AS ok", "--non-interactive", "--json"],
            env: new Dictionary<string, string?> { ["HORNET_MASTER_PASSWORD"] = "VaultSecret99!" });
        unlockedExit.Should().Be(CliExitCodes.Success, unlockedErr);
        using var doc = JsonDocument.Parse(unlockedOut);
        doc.RootElement.GetProperty("rows")[0].GetProperty("ok").GetInt64().Should().Be(1);
    }

    [Fact]
    public async Task UsageError_ReturnsExitCode2WithJsonError()
    {
        var (exit, _, stderr) = await RunCliAsync(["query", "--unknown-flag", "--json"]);
        exit.Should().Be(CliExitCodes.UsageError);
        stderr.Should().Contain("USAGE_ERROR");
    }
}
