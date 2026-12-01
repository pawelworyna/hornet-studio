using System;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using HornetStudio.Core.Common;
using HornetStudio.Core.Database.Abstractions;
using HornetStudio.Core.Domain.Models;
using HornetStudio.Core.Services;
using HornetStudio.Core.Storage;
using HornetStudio.Core.Storage.Security;

namespace HornetStudio.Desktop.ViewModels;

public sealed partial class MainViewModel : ViewModelBase
{
    private readonly HornetDbContext _dbContext;
    private readonly MasterPasswordVault _vault;
    private readonly IDatabaseClientFactory _clientFactory;
    private readonly IExportImportService _exportImportService;
    private readonly IBackupRestoreService _backupRestoreService;
    private readonly IClipboardService? _clipboardService;
    private readonly ISqlFormatterService? _sqlFormatter;
    private readonly IConnectionProfileService _profileService;

    [ObservableProperty]
    private ViewModelBase? _currentPage;

    [ObservableProperty]
    private string _statusText = "Ready";

    [ObservableProperty]
    private string _appTitle = $"HornetStudio {AppVersion.DisplayVersion}";

    public string VersionDisplay => $"HornetStudio {AppVersion.DisplayVersion}";

    public MainViewModel(
        HornetDbContext dbContext,
        MasterPasswordVault vault,
        IDatabaseClientFactory clientFactory,
        IExportImportService exportImportService,
        IBackupRestoreService backupRestoreService,
        IClipboardService? clipboardService = null,
        ISqlFormatterService? sqlFormatter = null,
        IConnectionProfileService? profileService = null)
    {
        _dbContext = dbContext;
        _vault = vault;
        _clientFactory = clientFactory;
        _exportImportService = exportImportService;
        _backupRestoreService = backupRestoreService;
        _clipboardService = clipboardService;
        _sqlFormatter = sqlFormatter;
        _profileService = profileService ?? new ConnectionProfileService(dbContext, clientFactory);

        ShowConnectionManager();
    }

    // Default parameterless constructor for XAML previewer
    public MainViewModel()
    {
        _dbContext = null!;
        _vault = null!;
        _clientFactory = null!;
        _exportImportService = null!;
        _backupRestoreService = null!;
        _clipboardService = null;
        _profileService = null!;
    }

    public void ShowConnectionManager()
    {
        var connManager = new ConnectionManagerViewModel(
            _dbContext,
            _vault,
            _clientFactory,
            onConnected: OnConnectedToDatabase);

        CurrentPage = connManager;
        AppTitle = $"HornetStudio {AppVersion.DisplayVersion} - Connection Manager";
        StatusText = "Ready";

        _ = connManager.InitializeAsync();
    }

    private void OnConnectedToDatabase(IDatabaseClient client)
    {
        var workspace = new WorkspaceViewModel(
            client,
            _dbContext,
            _exportImportService,
            _backupRestoreService,
            onDisconnect: ShowConnectionManager,
            clipboardService: _clipboardService,
            sqlFormatter: _sqlFormatter);

        CurrentPage = workspace;
        AppTitle = $"HornetStudio {AppVersion.DisplayVersion} - {client.Config.Name} ({client.Config.ConnectionType})";
        StatusText = $"Connected to {client.Config.Name}";

        _ = workspace.InitializeAsync();
    }

    /// <summary>
    /// Handles Desktop CLI startup arguments (e.g. --connect &lt;name&gt;, --file &lt;path&gt;, or a database file path).
    /// </summary>
    public async Task HandleStartupArgsAsync(string[]? args)
    {
        if (args == null || args.Length == 0)
            return;

        string? connectName = null;
        string? filePath = null;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if ((arg == "--connect" || arg == "-c") && i + 1 < args.Length)
            {
                connectName = args[++i];
            }
            else if ((arg == "--file" || arg == "-f") && i + 1 < args.Length)
            {
                filePath = args[++i];
            }
            else if (!arg.StartsWith('-') && IsSupportedDatabaseFile(arg))
            {
                filePath = arg;
            }
        }

        try
        {
            ConnectionConfig? config = null;

            if (!string.IsNullOrWhiteSpace(connectName))
            {
                var entity = await _profileService.FindAsync(connectName);
                if (entity == null)
                {
                    StatusText = $"Startup connection '{connectName}' not found.";
                    return;
                }

                if (_vault.IsMasterPasswordConfigured() && !_vault.IsUnlocked() &&
                    (!string.IsNullOrEmpty(entity.EncryptedPassword) || !string.IsNullOrEmpty(entity.EncryptedConnectionString)))
                {
                    StatusText = $"Unlock credential vault to connect to '{entity.Name}'.";
                    return;
                }

                config = _profileService.ToConnectionConfig(entity, _vault);
            }
            else if (!string.IsNullOrWhiteSpace(filePath))
            {
                config = ConnectionUrlParser.Parse(filePath);
            }

            if (config == null)
                return;

            StatusText = $"Connecting to {config.Name}...";
            var client = _clientFactory.CreateClient(config);
            await client.ConnectAsync();
            OnConnectedToDatabase(client);
        }
        catch (Exception ex)
        {
            StatusText = $"Startup connection failed: {ex.Message}";
        }
    }

    private static bool IsSupportedDatabaseFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".db" or ".sqlite" or ".sqlite3" or ".duckdb" or ".fdb" or ".gdb" or ".accdb" or ".mdb";
    }
}
