using System.Text.Json;
using HornetStudio.Core.Database.Abstractions;
using HornetStudio.Core.Domain.Models;
using HornetStudio.Core.Network;
using HornetStudio.Core.Storage;
using HornetStudio.Core.Storage.Entities;
using HornetStudio.Core.Storage.Security;
using Microsoft.EntityFrameworkCore;

namespace HornetStudio.Core.Services;

/// <summary>
/// Represents an active database connection and any associated SSH tunnel, ensuring deterministic cleanup.
/// </summary>
public sealed class ActiveDatabaseSession : IAsyncDisposable
{
    public IDatabaseClient Client { get; }
    public ISshTunnelService? SshTunnel { get; }
    public ConnectionConfig EffectiveConfig { get; }

    public ActiveDatabaseSession(IDatabaseClient client, ConnectionConfig effectiveConfig, ISshTunnelService? sshTunnel = null)
    {
        Client = client;
        EffectiveConfig = effectiveConfig;
        SshTunnel = sshTunnel;
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        if (SshTunnel != null)
        {
            await SshTunnel.DisposeAsync();
        }
    }
}

public interface IConnectionProfileService
{
    Task<IReadOnlyList<SavedConnectionEntity>> ListAsync(CancellationToken ct = default);
    Task<SavedConnectionEntity?> FindAsync(string nameOrId, CancellationToken ct = default);
    ConnectionConfig ToConnectionConfig(SavedConnectionEntity entity, ISecretVault vault);
    Task<SavedConnectionEntity> SaveAsync(ConnectionConfig config, ISecretVault vault, CancellationToken ct = default);
    Task<bool> DeleteAsync(string nameOrId, CancellationToken ct = default);
    Task<ActiveDatabaseSession> OpenSessionAsync(ConnectionConfig config, CancellationToken ct = default);
}

public class ConnectionProfileService : IConnectionProfileService
{
    private readonly HornetDbContext _dbContext;
    private readonly IDatabaseClientFactory _clientFactory;

    public ConnectionProfileService(HornetDbContext dbContext, IDatabaseClientFactory clientFactory)
    {
        _dbContext = dbContext;
        _clientFactory = clientFactory;
    }

    public async Task<IReadOnlyList<SavedConnectionEntity>> ListAsync(CancellationToken ct = default)
    {
        return await _dbContext.SavedConnections
            .OrderByDescending(c => c.IsPinned)
            .ThenBy(c => c.Name)
            .ToListAsync(ct);
    }

    public async Task<SavedConnectionEntity?> FindAsync(string nameOrId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(nameOrId))
            return null;

        var trimmed = nameOrId.Trim();

        if (Guid.TryParse(trimmed, out var guid))
        {
            var byId = await _dbContext.SavedConnections.FirstOrDefaultAsync(c => c.Id == guid, ct);
            if (byId != null)
                return byId;
        }

        var all = await _dbContext.SavedConnections.ToListAsync(ct);
        return all.FirstOrDefault(c => string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public ConnectionConfig ToConnectionConfig(SavedConnectionEntity entity, ISecretVault vault)
    {
        var config = new ConnectionConfig
        {
            Id = entity.Id,
            Name = entity.Name,
            ConnectionType = entity.ConnectionType,
            Host = entity.Host,
            Port = entity.Port,
            DefaultDatabase = entity.DefaultDatabase,
            Username = entity.Username,
            DatabasePath = entity.DatabasePath,
            UseConnectionString = entity.UseConnectionString,
            LabelColor = entity.LabelColor ?? "#10B981",
            FolderId = entity.FolderId,
            ReadOnlyMode = entity.ReadOnlyMode,
            IsPinned = entity.IsPinned
        };

        if (!string.IsNullOrEmpty(entity.EncryptedPassword))
        {
            config.Password = vault.Decrypt(entity.EncryptedPassword);
        }

        if (!string.IsNullOrEmpty(entity.EncryptedConnectionString))
        {
            config.ConnectionString = vault.Decrypt(entity.EncryptedConnectionString);
        }

        if (!string.IsNullOrEmpty(entity.SslConfigJson))
        {
            config.Ssl = JsonSerializer.Deserialize<SslConfig>(entity.SslConfigJson) ?? new();
        }

        if (!string.IsNullOrEmpty(entity.SshConfigJson))
        {
            config.Ssh = JsonSerializer.Deserialize<SshTunnelConfig>(entity.SshConfigJson) ?? new();
        }

        return config;
    }

    public async Task<SavedConnectionEntity> SaveAsync(ConnectionConfig config, ISecretVault vault, CancellationToken ct = default)
    {
        var existing = await _dbContext.SavedConnections.FirstOrDefaultAsync(c => c.Id == config.Id, ct);
        if (existing == null && !string.IsNullOrWhiteSpace(config.Name))
        {
            var all = await _dbContext.SavedConnections.ToListAsync(ct);
            existing = all.FirstOrDefault(c => string.Equals(c.Name, config.Name, StringComparison.OrdinalIgnoreCase));
        }

        var entity = existing ?? new SavedConnectionEntity { Id = config.Id, CreatedAt = DateTime.UtcNow };
        entity.Name = config.Name;
        entity.ConnectionType = config.ConnectionType;
        entity.Host = config.Host;
        entity.Port = config.Port;
        entity.DefaultDatabase = config.DefaultDatabase;
        entity.Username = config.Username;
        entity.EncryptedPassword = string.IsNullOrEmpty(config.Password) ? null : vault.Encrypt(config.Password);
        entity.DatabasePath = config.DatabasePath;
        entity.UseConnectionString = config.UseConnectionString;
        entity.EncryptedConnectionString = string.IsNullOrEmpty(config.ConnectionString) ? null : vault.Encrypt(config.ConnectionString);
        entity.SslConfigJson = JsonSerializer.Serialize(config.Ssl);
        entity.SshConfigJson = JsonSerializer.Serialize(config.Ssh);
        entity.LabelColor = config.LabelColor;
        entity.FolderId = config.FolderId;
        entity.ReadOnlyMode = config.ReadOnlyMode;
        entity.IsPinned = config.IsPinned;
        entity.UpdatedAt = DateTime.UtcNow;

        if (existing == null)
        {
            _dbContext.SavedConnections.Add(entity);
        }

        await _dbContext.SaveChangesAsync(ct);
        return entity;
    }

    public async Task<bool> DeleteAsync(string nameOrId, CancellationToken ct = default)
    {
        var entity = await FindAsync(nameOrId, ct);
        if (entity == null)
            return false;

        _dbContext.SavedConnections.Remove(entity);
        await _dbContext.SaveChangesAsync(ct);
        return true;
    }

    public Task<ActiveDatabaseSession> OpenSessionAsync(ConnectionConfig config, CancellationToken ct = default)
        => OpenSessionAsync(_clientFactory, config, ct);

    public static async Task<ActiveDatabaseSession> OpenSessionAsync(
        IDatabaseClientFactory clientFactory,
        ConnectionConfig config,
        CancellationToken ct = default)
    {
        ISshTunnelService? tunnel = null;
        var effectiveConfig = config;

        if (config.Ssh.Enabled && !string.IsNullOrWhiteSpace(config.Ssh.Host))
        {
            tunnel = new SshTunnelService();
            try
            {
                var targetPort = config.GetEffectivePort();
                var localPort = await tunnel.StartTunnelAsync(config.Ssh, config.Host, targetPort, ct);
                effectiveConfig = new ConnectionConfig
                {
                    Id = config.Id,
                    Name = config.Name,
                    ConnectionType = config.ConnectionType,
                    Host = "127.0.0.1",
                    Port = (int)localPort,
                    DefaultDatabase = config.DefaultDatabase,
                    Username = config.Username,
                    Password = config.Password,
                    DatabasePath = config.DatabasePath,
                    UseConnectionString = config.UseConnectionString,
                    ConnectionString = config.ConnectionString,
                    Ssl = config.Ssl,
                    Ssh = config.Ssh,
                    LabelColor = config.LabelColor,
                    FolderId = config.FolderId,
                    ReadOnlyMode = config.ReadOnlyMode,
                    IsPinned = config.IsPinned
                };
            }
            catch
            {
                await tunnel.DisposeAsync();
                throw;
            }
        }

        var client = clientFactory.CreateClient(effectiveConfig);
        try
        {
            await client.ConnectAsync(ct);
            return new ActiveDatabaseSession(client, effectiveConfig, tunnel);
        }
        catch
        {
            await client.DisposeAsync();
            if (tunnel != null)
                await tunnel.DisposeAsync();
            throw;
        }
    }
}
