using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.Services.Database;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.Database;

public sealed class RepositoryRoundTripTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();
    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task AccessRule_filters_and_writes_are_scoped_to_the_matching_record()
    {
        var repo = new AccessRuleRepository(_db.Context, NullLogger<AccessRuleRepository>.Instance);
        var first = await repo.AddAccessRuleAsync(new AccessRuleLocal { Name = "Entrada principal", Status = "active", Priority = 2 });
        var other = await repo.AddAccessRuleAsync(new AccessRuleLocal { Name = "other" });
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { first.Id, other.Id }, (await repo.GetAllAccessRulesAsync()).Select(x => x.Id));
        Assert.Equal(2, (await repo.SearchAccessRulesAsync()).Count);
        Assert.Empty(await repo.SearchAccessRulesAsync("principal", "active", 3));
        Assert.Empty(await repo.SearchAccessRulesAsync("absent", "active", 2));
        Assert.Empty(await repo.SearchAccessRulesAsync("principal", "disabled", 2));
        var match = Assert.Single(await repo.SearchAccessRulesAsync("principal", "active", 2));
        Assert.Equal(first.Id, match.Id);
        Assert.Empty(_db.Context.ChangeTracker.Entries<AccessRuleLocal>());
        match.Name = "updated";
        Assert.True(await repo.UpdateAccessRuleAsync(match));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("updated", (await repo.GetAccessRuleByIdAsync(first.Id))?.Name);
        Assert.True(await repo.DeleteAccessRuleAsync(first.Id));
        Assert.False(await repo.DeleteAccessRuleAsync(first.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllAccessRulesAsync()).Id);
    }

    [Fact]
    public async Task Card_filters_and_writes_are_scoped_to_the_matching_record()
    {
        var repo = new CardRepository(_db.Context, NullLogger<CardRepository>.Instance);
        var first = await repo.AddCardAsync(new CardLocal { UserId = 42, Status = "active", Value = "card-fixture" });
        var other = await repo.AddCardAsync(new CardLocal { UserId = 99 });
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { first.Id, other.Id }, (await repo.GetAllCardsAsync()).Select(x => x.Id));
        Assert.Equal(2, (await repo.SearchCardsAsync()).Count);
        Assert.Empty(await repo.SearchCardsAsync(42, "disabled"));
        Assert.Empty(await repo.SearchCardsAsync(99, "active"));
        var match = Assert.Single(await repo.SearchCardsAsync(42, "active"));
        Assert.Equal(first.Id, match.Id);
        Assert.Empty(_db.Context.ChangeTracker.Entries<CardLocal>());
        match.Value = "updated";
        Assert.True(await repo.UpdateCardAsync(match));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("updated", (await repo.GetCardByIdAsync(first.Id))?.Value);
        Assert.True(await repo.DeleteCardAsync(first.Id));
        Assert.False(await repo.DeleteCardAsync(first.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllCardsAsync()).Id);
    }

    [Fact]
    public async Task QRCode_filters_and_writes_are_scoped_to_the_matching_record()
    {
        var repo = new QRCodeRepository(_db.Context, NullLogger<QRCodeRepository>.Instance);
        var first = await repo.AddQRCodeAsync(new QRCodeLocal { UserId = 43, Status = "active", Value = "qr-fixture" });
        var other = await repo.AddQRCodeAsync(new QRCodeLocal { UserId = 99 });
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { first.Id, other.Id }, (await repo.GetAllQRCodesAsync()).Select(x => x.Id));
        Assert.Equal(2, (await repo.SearchQRCodesAsync()).Count);
        Assert.Empty(await repo.SearchQRCodesAsync(44, "active"));
        Assert.Empty(await repo.SearchQRCodesAsync(43, "disabled"));
        var match = Assert.Single(await repo.SearchQRCodesAsync(43, "active"));
        Assert.Equal(first.Id, match.Id);
        Assert.Empty(_db.Context.ChangeTracker.Entries<QRCodeLocal>());
        match.Value = "updated";
        Assert.True(await repo.UpdateQRCodeAsync(match));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("updated", (await repo.GetQRCodeByIdAsync(first.Id))?.Value);
        Assert.True(await repo.DeleteQRCodeAsync(first.Id));
        Assert.False(await repo.DeleteQRCodeAsync(first.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllQRCodesAsync()).Id);
    }

    [Fact]
    public async Task Device_filters_and_writes_are_scoped_to_the_matching_record()
    {
        var repo = new DeviceRepository(_db.Context, NullLogger<DeviceRepository>.Instance);
        var first = await repo.AddDeviceAsync(new DeviceLocal { Name = "Terminal A", Ip = "192.0.2.9" });
        var other = await repo.AddDeviceAsync(new DeviceLocal { Name = "other" });
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { first.Id, other.Id }, (await repo.GetAllDevicesAsync()).Select(x => x.Id));
        Assert.Equal(2, (await repo.SearchDevicesAsync()).Count);
        Assert.Empty(await repo.SearchDevicesAsync("inal A", "192.0.2.8"));
        Assert.Empty(await repo.SearchDevicesAsync("other", "192.0.2.9"));
        var match = Assert.Single(await repo.SearchDevicesAsync("inal A", "192.0.2.9"));
        Assert.Equal(first.Id, match.Id);
        Assert.Empty(_db.Context.ChangeTracker.Entries<DeviceLocal>());
        match.Name = "updated";
        Assert.True(await repo.UpdateDeviceAsync(match));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("updated", (await repo.GetDeviceByIdAsync(first.Id))?.Name);
        Assert.True(await repo.DeleteDeviceAsync(first.Id));
        Assert.False(await repo.DeleteDeviceAsync(first.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllDevicesAsync()).Id);
    }

    [Fact]
    public async Task Group_filters_and_writes_are_scoped_to_the_matching_record()
    {
        var repo = new GroupRepository(_db.Context, NullLogger<GroupRepository>.Instance);
        var first = await repo.AddGroupAsync(new GroupLocal { Name = "Grupo local", Status = "active" });
        var other = await repo.AddGroupAsync(new GroupLocal { Name = "other" });
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { first.Id, other.Id }, (await repo.GetAllGroupsAsync()).Select(x => x.Id));
        Assert.Equal(2, (await repo.SearchGroupsAsync()).Count);
        Assert.Empty(await repo.SearchGroupsAsync("local", "archived"));
        Assert.Empty(await repo.SearchGroupsAsync("other", "active"));
        var match = Assert.Single(await repo.SearchGroupsAsync("local", "active"));
        Assert.Equal(first.Id, match.Id);
        Assert.Empty(_db.Context.ChangeTracker.Entries<GroupLocal>());
        match.Name = "updated";
        Assert.True(await repo.UpdateGroupAsync(match));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("updated", (await repo.GetGroupByIdAsync(first.Id))?.Name);
        Assert.True(await repo.DeleteGroupAsync(first.Id));
        Assert.False(await repo.DeleteGroupAsync(first.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllGroupsAsync()).Id);
    }

    [Fact]
    public async Task Config_filters_and_writes_are_scoped_to_the_matching_record()
    {
        var repo = new ConfigRepository(_db.Context, NullLogger<ConfigRepository>.Instance);
        var first = await repo.AddConfigAsync(new ConfigLocal { Group = "system", Key = "mode", Value = "Local" });
        var other = await repo.AddConfigAsync(new ConfigLocal { Group = "other" });
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { first.Id, other.Id }, (await repo.GetAllConfigsAsync()).Select(x => x.Id));
        Assert.Equal(2, (await repo.SearchConfigsAsync()).Count);
        Assert.Empty(await repo.SearchConfigsAsync("system", "mode", "local"));
        Assert.Empty(await repo.SearchConfigsAsync("other", "mode", "Local"));
        Assert.Empty(await repo.SearchConfigsAsync("system", "other", "Local"));
        var match = Assert.Single(await repo.SearchConfigsAsync("system", "mode", "Local"));
        Assert.Equal(first.Id, match.Id);
        Assert.Empty(_db.Context.ChangeTracker.Entries<ConfigLocal>());
        match.Value = "updated";
        Assert.True(await repo.UpdateConfigAsync(match));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("updated", (await repo.GetConfigByIdAsync(first.Id))?.Value);
        Assert.True(await repo.DeleteConfigAsync(first.Id));
        Assert.False(await repo.DeleteConfigAsync(first.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllConfigsAsync()).Id);
    }

    [Fact]
    public async Task Log_filters_and_writes_are_scoped_to_the_matching_record()
    {
        var repo = new LogRepository(_db.Context, NullLogger<LogRepository>.Instance);
        var first = await repo.AddLogAsync(new LogLocal { Level = "info", Source = "startup" });
        var other = await repo.AddLogAsync(new LogLocal { Level = "other" });
        var stamp = DateTime.UnixEpoch;
        first.CreatedAt = stamp;
        Assert.True(await repo.UpdateLogAsync(first));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { other.Id, first.Id }, (await repo.GetAllLogsAsync()).Select(x => x.Id));
        Assert.Equal(2, (await repo.SearchLogsAsync()).Count);
        Assert.Empty(await repo.SearchLogsAsync("info", "startup", stamp.AddSeconds(1)));
        Assert.Empty(await repo.SearchLogsAsync("other", "startup"));
        Assert.Empty(await repo.SearchLogsAsync("info", "other"));
        Assert.Empty(await repo.SearchLogsAsync("info", "startup", endDate: stamp.AddSeconds(-1)));
        var match = Assert.Single(await repo.SearchLogsAsync("info", "startup", stamp, stamp));
        Assert.Equal(first.Id, match.Id);
        Assert.Empty(_db.Context.ChangeTracker.Entries<LogLocal>());
        match.Message = "updated";
        Assert.True(await repo.UpdateLogAsync(match));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("updated", (await repo.GetLogByIdAsync(first.Id))?.Message);
        Assert.True(await repo.DeleteLogAsync(first.Id));
        Assert.False(await repo.DeleteLogAsync(first.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllLogsAsync()).Id);
    }

    [Fact]
    public async Task Sync_filters_and_writes_are_scoped_to_the_matching_record()
    {
        var repo = new SyncRepository(_db.Context, NullLogger<SyncRepository>.Instance);
        var first = await repo.AddSyncAsync(new SyncLocal { SyncType = "users", Status = "done" });
        var other = await repo.AddSyncAsync(new SyncLocal { SyncType = "other" });
        var stamp = DateTime.UnixEpoch;
        first.StartedAt = stamp;
        Assert.True(await repo.UpdateSyncAsync(first));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { other.Id, first.Id }, (await repo.GetAllSyncsAsync()).Select(x => x.Id));
        Assert.Equal(2, (await repo.SearchSyncsAsync()).Count);
        Assert.Empty(await repo.SearchSyncsAsync("users", "done", endDate: stamp.AddSeconds(-1)));
        Assert.Empty(await repo.SearchSyncsAsync("other", "done"));
        Assert.Empty(await repo.SearchSyncsAsync("users", "other"));
        Assert.Empty(await repo.SearchSyncsAsync("users", "done", stamp.AddSeconds(1)));
        var match = Assert.Single(await repo.SearchSyncsAsync("users", "done", stamp, stamp));
        Assert.Equal(first.Id, match.Id);
        Assert.Empty(_db.Context.ChangeTracker.Entries<SyncLocal>());
        match.Message = "updated";
        Assert.True(await repo.UpdateSyncAsync(match));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("updated", (await repo.GetSyncByIdAsync(first.Id))?.Message);
        Assert.True(await repo.DeleteSyncAsync(first.Id));
        Assert.False(await repo.DeleteSyncAsync(first.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllSyncsAsync()).Id);
    }

    [Fact]
    public async Task Logo_filters_and_writes_are_scoped_to_the_matching_record()
    {
        var repo = new LogoRepository(_db.Context, NullLogger<LogoRepository>.Instance);
        var first = await repo.AddLogoAsync(new LogoLocal { Format = "png", Description = "Marca local" });
        var other = await repo.AddLogoAsync(new LogoLocal { Format = "other" });
        var stamp = DateTime.UnixEpoch;
        first.CreatedAt = stamp;
        Assert.True(await repo.UpdateLogoAsync(first));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { first.Id, other.Id }, (await repo.GetAllLogosAsync()).Select(x => x.Id));
        Assert.Equal(2, (await repo.SearchLogosAsync()).Count);
        Assert.Empty(await repo.SearchLogosAsync("png", "local", stamp.AddDays(1)));
        Assert.Empty(await repo.SearchLogosAsync("other", "local"));
        Assert.Empty(await repo.SearchLogosAsync("png", "other"));
        Assert.Empty(await repo.SearchLogosAsync("png", "local", endDate: stamp.AddDays(-1)));
        var match = Assert.Single(await repo.SearchLogosAsync("png", "local", stamp, stamp));
        Assert.Equal(first.Id, match.Id);
        Assert.Empty(_db.Context.ChangeTracker.Entries<LogoLocal>());
        match.Description = "updated";
        Assert.True(await repo.UpdateLogoAsync(match));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("updated", (await repo.GetLogoByIdAsync(first.Id))?.Description);
        Assert.True(await repo.DeleteLogoAsync(first.Id));
        Assert.False(await repo.DeleteLogoAsync(first.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllLogosAsync()).Id);
    }

    [Fact]
    public async Task Photo_filters_and_writes_are_scoped_to_the_matching_record()
    {
        var repo = new PhotoRepository(_db.Context, NullLogger<PhotoRepository>.Instance);
        var first = await repo.AddPhotoAsync(new PhotoLocal { UserId = 42, Format = "png", FileName = "fixture.png" });
        var other = await repo.AddPhotoAsync(new PhotoLocal { UserId = 99 });
        var stamp = DateTime.UnixEpoch;
        first.CreatedAt = stamp;
        Assert.True(await repo.UpdatePhotoAsync(first));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { first.Id, other.Id }, (await repo.GetAllPhotosAsync()).Select(x => x.Id));
        Assert.Equal(2, (await repo.SearchPhotosAsync()).Count);
        Assert.Empty(await repo.SearchPhotosAsync(42, "png", endDate: stamp.AddDays(-1)));
        Assert.Empty(await repo.SearchPhotosAsync(99, "png"));
        Assert.Empty(await repo.SearchPhotosAsync(42, "other"));
        Assert.Empty(await repo.SearchPhotosAsync(42, "png", stamp.AddDays(1)));
        var match = Assert.Single(await repo.SearchPhotosAsync(42, "png", stamp, stamp));
        Assert.Equal(first.Id, match.Id);
        Assert.Empty(_db.Context.ChangeTracker.Entries<PhotoLocal>());
        match.FileName = "updated";
        Assert.True(await repo.UpdatePhotoAsync(match));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("updated", (await repo.GetPhotoByIdAsync(first.Id))?.FileName);
        Assert.True(await repo.DeletePhotoAsync(first.Id));
        Assert.False(await repo.DeletePhotoAsync(first.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllPhotosAsync()).Id);
    }
}
