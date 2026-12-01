using FluentAssertions;
using HornetStudio.Core.Database.Common;
using HornetStudio.Core.Domain.Enums;
using HornetStudio.Core.Domain.Models;
using HornetStudio.Core.Services;
using HornetStudio.Core.Storage;
using HornetStudio.Core.Storage.Security;
using Microsoft.EntityFrameworkCore;

namespace HornetStudio.Tests.Services;

public class ConnectionProfileServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly HornetDbContext _db;
    private readonly MasterPasswordVault _vault;
    private readonly ConnectionProfileService _service;

    public ConnectionProfileServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"hornet_prof_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "hornet.db");
        var opts = new DbContextOptionsBuilder<HornetDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        _db = new HornetDbContext(opts);
        _db.Database.EnsureCreated();
        _vault = new MasterPasswordVault(_tempDir);
        _service = new ConnectionProfileService(_db, new DatabaseClientFactory());
    }

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task SaveFindConvertAndDelete_PreservesSecretsAndReadOnlyFlag()
    {
        var config = new ConnectionConfig
        {
            Name = "prod-readonly",
            ConnectionType = ConnectionType.PostgreSql,
            Host = "db.example.com",
            Port = 5432,
            DefaultDatabase = "app",
            Username = "reader",
            Password = "super-secret-password",
            ReadOnlyMode = true,
            UseConnectionString = true,
            ConnectionString = "Host=db.example.com;Database=app;"
        };

        var saved = await _service.SaveAsync(config, _vault);
        saved.EncryptedPassword.Should().StartWith("enc:v1:");
        saved.EncryptedConnectionString.Should().StartWith("enc:v1:");

        var byName = await _service.FindAsync("PROD-READONLY");
        byName.Should().NotBeNull();

        var byId = await _service.FindAsync(saved.Id.ToString());
        byId.Should().NotBeNull();

        var restored = _service.ToConnectionConfig(byName!, _vault);
        restored.Password.Should().Be("super-secret-password");
        restored.ConnectionString.Should().Be("Host=db.example.com;Database=app;");
        restored.ReadOnlyMode.Should().BeTrue();

        var deleted = await _service.DeleteAsync("prod-readonly");
        deleted.Should().BeTrue();
        (await _service.ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ToConnectionConfig_ThrowsWhenMasterPasswordVaultIsLocked()
    {
        _vault.SetMasterPassword("Master123!");
        await _service.SaveAsync(new ConnectionConfig
        {
            Name = "locked-db",
            ConnectionType = ConnectionType.MySql,
            Host = "localhost",
            Password = "secret"
        }, _vault);

        _vault.Lock();
        var entity = await _service.FindAsync("locked-db");
        var act = () => _service.ToConnectionConfig(entity!, _vault);
        act.Should().Throw<InvalidOperationException>();
    }
}
