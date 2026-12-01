using System.Text;
using HornetStudio.Core.Database.Abstractions;
using HornetStudio.Core.Database.Common;
using HornetStudio.Core.Domain.Enums;
using HornetStudio.Core.Domain.Models;
using HornetStudio.Core.Services;
using HornetStudio.Core.Storage;
using HornetStudio.Core.Storage.Security;
using Microsoft.EntityFrameworkCore;

namespace HornetStudio.Cli;

/// <summary>
/// Runtime abstraction for CLI I/O, environment variables, storage paths, and service resolution.
/// Enables full in-process unit and integration testing of CLI commands.
/// </summary>
public sealed class CliRuntime
{
    public TextWriter Out { get; }
    public TextWriter Error { get; }
    public TextReader In { get; }
    public bool IsOutputRedirected { get; }
    public bool IsInputRedirected { get; }
    public Func<string, string?> GetEnvironmentVariable { get; }
    public Func<string, string?>? InteractivePasswordPrompt { get; }
    public string DefaultDataDir { get; }

    public CliRuntime(
        TextWriter @out,
        TextWriter error,
        TextReader @in,
        bool isOutputRedirected,
        bool isInputRedirected,
        Func<string, string?> getEnvironmentVariable,
        Func<string, string?>? interactivePasswordPrompt,
        string defaultDataDir)
    {
        Out = @out;
        Error = error;
        In = @in;
        IsOutputRedirected = isOutputRedirected;
        IsInputRedirected = isInputRedirected;
        GetEnvironmentVariable = getEnvironmentVariable;
        InteractivePasswordPrompt = interactivePasswordPrompt;
        DefaultDataDir = defaultDataDir;
    }

    public static CliRuntime CreateDefault()
    {
        var defaultDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "HornetStudio");

        return new CliRuntime(
            Console.Out,
            Console.Error,
            Console.In,
            Console.IsOutputRedirected,
            Console.IsInputRedirected,
            Environment.GetEnvironmentVariable,
            ReadPasswordFromConsole,
            defaultDataDir);
    }

    public CliServiceScope CreateScope(string? dataDirOverride = null)
    {
        var dir = string.IsNullOrWhiteSpace(dataDirOverride) ? DefaultDataDir : dataDirOverride;
        return new CliServiceScope(dir);
    }

    public void EnsureVaultUnlocked(
        MasterPasswordVault vault,
        string? masterPasswordOption,
        bool nonInteractive)
    {
        if (!vault.IsMasterPasswordConfigured() || vault.IsUnlocked())
            return;

        var candidate = !string.IsNullOrEmpty(masterPasswordOption)
            ? masterPasswordOption
            : GetEnvironmentVariable("HORNET_MASTER_PASSWORD");

        if (!string.IsNullOrEmpty(candidate))
        {
            if (vault.Unlock(candidate))
                return;

            throw new CliException(
                CliExitCodes.ConnectionError,
                "INVALID_MASTER_PASSWORD",
                "Invalid master password.",
                "Verify HORNET_MASTER_PASSWORD or --master-password.");
        }

        if (nonInteractive || IsInputRedirected || InteractivePasswordPrompt == null)
        {
            throw new CliException(
                CliExitCodes.ConnectionError,
                "VAULT_LOCKED",
                "Credential vault is locked and cannot prompt for a password in non-interactive mode.",
                "Set HORNET_MASTER_PASSWORD or pass --master-password.");
        }

        var prompted = InteractivePasswordPrompt("Master password: ");
        if (string.IsNullOrEmpty(prompted) || !vault.Unlock(prompted))
        {
            throw new CliException(
                CliExitCodes.ConnectionError,
                "INVALID_MASTER_PASSWORD",
                "Failed to unlock credential vault with provided password.");
        }
    }

    public async Task<ConnectionConfig> ResolveConnectionConfigAsync(
        CliServiceScope scope,
        string? connectionNameOrId,
        string? url,
        string? connectionString,
        string? explicitTypeRaw,
        string? databaseOverride,
        bool readOnlyFlag,
        string? masterPasswordOption,
        bool nonInteractive,
        CancellationToken ct)
    {
        ConnectionType? explicitType = null;
        if (!string.IsNullOrWhiteSpace(explicitTypeRaw))
        {
            if (!Enum.TryParse<ConnectionType>(explicitTypeRaw.Trim(), ignoreCase: true, out var parsedType))
            {
                throw new CliException(
                    CliExitCodes.UsageError,
                    "INVALID_ENGINE_TYPE",
                    $"Unknown database engine type '{explicitTypeRaw}'.",
                    "Run 'hornet version' to list supported database engine names.");
            }
            explicitType = parsedType;
        }

        var envConn = GetEnvironmentVariable("HORNET_CONNECTION");
        var envUrl = GetEnvironmentVariable("HORNET_URL");

        ConnectionConfig config;

        if (!string.IsNullOrWhiteSpace(connectionNameOrId))
        {
            config = await LoadProfileConfigAsync(scope, connectionNameOrId, masterPasswordOption, nonInteractive, ct);
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            config = ParseUrlSafe(url, explicitType);
        }
        else if (!string.IsNullOrWhiteSpace(connectionString))
        {
            if (!explicitType.HasValue)
            {
                throw new CliException(
                    CliExitCodes.UsageError,
                    "TYPE_REQUIRED",
                    "--type is required when specifying --connection-string.",
                    "Example: --connection-string \"Host=localhost;...\" --type PostgreSql");
            }
            config = new ConnectionConfig
            {
                Name = $"{explicitType.Value}:connection-string",
                ConnectionType = explicitType.Value,
                UseConnectionString = true,
                ConnectionString = connectionString
            };
        }
        else if (!string.IsNullOrWhiteSpace(envConn))
        {
            config = await LoadProfileConfigAsync(scope, envConn, masterPasswordOption, nonInteractive, ct);
        }
        else if (!string.IsNullOrWhiteSpace(envUrl))
        {
            config = ParseUrlSafe(envUrl, explicitType);
        }
        else
        {
            throw new CliException(
                CliExitCodes.UsageError,
                "CONNECTION_REQUIRED",
                "No database connection specified.",
                "Pass --connection <name>, --url <uri-or-path>, or set HORNET_CONNECTION / HORNET_URL.");
        }

        if (readOnlyFlag)
            config.ReadOnlyMode = true;

        if (!string.IsNullOrWhiteSpace(databaseOverride))
            config.DefaultDatabase = databaseOverride.Trim();

        return config;
    }

    private async Task<ConnectionConfig> LoadProfileConfigAsync(
        CliServiceScope scope,
        string nameOrId,
        string? masterPasswordOption,
        bool nonInteractive,
        CancellationToken ct)
    {
        var entity = await scope.Profiles.FindAsync(nameOrId, ct)
            ?? throw new CliException(
                CliExitCodes.NotFound,
                "CONNECTION_NOT_FOUND",
                $"Saved connection '{nameOrId}' was not found.",
                "Run 'hornet connections list' to see available saved profiles.");

        if (!string.IsNullOrEmpty(entity.EncryptedPassword) || !string.IsNullOrEmpty(entity.EncryptedConnectionString))
        {
            EnsureVaultUnlocked(scope.Vault, masterPasswordOption, nonInteractive);
        }

        try
        {
            return scope.Profiles.ToConnectionConfig(entity, scope.Vault);
        }
        catch (InvalidOperationException ex)
        {
            throw new CliException(CliExitCodes.ConnectionError, "VAULT_LOCKED", ex.Message,
                "Set HORNET_MASTER_PASSWORD or pass --master-password.");
        }
    }

    private static ConnectionConfig ParseUrlSafe(string url, ConnectionType? explicitType)
    {
        try
        {
            return ConnectionUrlParser.Parse(url, explicitType);
        }
        catch (ArgumentException ex)
        {
            throw new CliException(CliExitCodes.UsageError, "INVALID_URL", ex.Message);
        }
    }

    private static string? ReadPasswordFromConsole(string prompt)
    {
        Console.Error.Write(prompt);
        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                break;
            }
            if (key.Key == ConsoleKey.Backspace && sb.Length > 0)
            {
                sb.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
            }
        }
        return sb.ToString();
    }
}

public sealed class CliServiceScope : IDisposable
{
    private readonly Lazy<HornetDbContext> _dbContext;
    private readonly Lazy<MasterPasswordVault> _vault;
    private readonly Lazy<IConnectionProfileService> _profiles;

    public string DataDirectory { get; }
    public IDatabaseClientFactory ClientFactory { get; }
    public IExportImportService ExportImport { get; }
    public IBackupRestoreService BackupRestore { get; }
    public ISqlFormatterService SqlFormatter { get; }

    public HornetDbContext DbContext => _dbContext.Value;
    public MasterPasswordVault Vault => _vault.Value;
    public IConnectionProfileService Profiles => _profiles.Value;

    public CliServiceScope(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        ClientFactory = new DatabaseClientFactory();
        ExportImport = new ExportImportService();
        BackupRestore = new BackupRestoreService();
        SqlFormatter = new SqlFormatterService();

        _dbContext = new Lazy<HornetDbContext>(() =>
        {
            Directory.CreateDirectory(DataDirectory);
            var dbPath = Path.Combine(DataDirectory, "hornet_studio.db");
            var options = new DbContextOptionsBuilder<HornetDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;
            var ctx = new HornetDbContext(options);
            ctx.Database.EnsureCreated();
            return ctx;
        });

        _vault = new Lazy<MasterPasswordVault>(() =>
        {
            Directory.CreateDirectory(DataDirectory);
            return new MasterPasswordVault(DataDirectory);
        });

        _profiles = new Lazy<IConnectionProfileService>(() =>
            new ConnectionProfileService(_dbContext.Value, ClientFactory));
    }

    public Task<ActiveDatabaseSession> OpenSessionAsync(ConnectionConfig config, CancellationToken ct = default)
        => ConnectionProfileService.OpenSessionAsync(ClientFactory, config, ct);

    public void Dispose()
    {
        if (_dbContext.IsValueCreated)
        {
            _dbContext.Value.Dispose();
        }
    }
}
