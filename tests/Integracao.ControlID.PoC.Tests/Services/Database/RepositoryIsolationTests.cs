using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.Database;

public sealed class RepositoryIsolationTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();
    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Protected_config_search_applies_limit_after_value_comparison()
    {
        const int limit = LocalDataQueryLimits.DefaultListLimit;
        var repo = new ConfigRepository(_db.Context, NullLogger<ConfigRepository>.Instance);
        _db.Context.Configs.AddRange(Enumerable.Range(1, limit + 3).Select(id => new ConfigLocal
        {
            Id = id,
            Group = "synthetic",
            Key = $"k{id}",
            Value = id <= 2 ? "OTHER" : "target"
        }));
        await _db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.Context.ChangeTracker.Clear();
        var matches = await repo.SearchConfigsAsync(group: "synthetic", value: "target");
        Assert.Equal(Enumerable.Range(3, limit).Select(id => (long)id), matches.Select(row => row.Id));
        Assert.All(matches, row => Assert.Equal("target", row.Value));
        Assert.Empty(_db.Context.ChangeTracker.Entries());
    }

    [Fact]
    public async Task User_search_combines_registration_and_partial_name_and_rejects_identity_collisions()
    {
        var repo = new UserRepository(_db.Context, NullLogger<UserRepository>.Instance);
        var first = await repo.AddUserAsync(new UserLocal
        {
            Name = "Teste local",
            Username = "fixture1",
            Email = "one@example.invalid",
            Registration = "001"
        });
        var other = await repo.AddUserAsync(new UserLocal
        {
            Name = "Teste remoto",
            Username = "fixture2",
            Email = "two@example.invalid",
            Registration = "002"
        });
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { first.Id, other.Id }, (await repo.GetAllUsersAsync()).Select(row => row.Id));
        Assert.Equal(2, (await repo.SearchUsersAsync()).Count);
        var target = Assert.Single(await repo.SearchUsersAsync("Teste", "001"));
        Assert.Equal(first.Id, target.Id);
        Assert.Empty(await repo.SearchUsersAsync("remoto", "001"));
        Assert.Empty(_db.Context.ChangeTracker.Entries());
        target.Email = other.Email.ToUpperInvariant();
        Assert.False(await repo.UpdateUserAsync(target));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(first.Email, (await repo.GetUserByIdAsync(first.Id))?.Email);
        Assert.True(await repo.DeleteUserAsync(first.Id));
        Assert.False(await repo.DeleteUserAsync(first.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllUsersAsync()).Id);
    }

    [Fact]
    public async Task Event_search_combines_type_status_and_inclusive_time_window()
    {
        var repo = new MonitorEventRepository(_db.Context, NullLogger<MonitorEventRepository>.Instance);
        var start = DateTime.UnixEpoch;
        MonitorEventLocal Event(int minute, string type = "fixture", string status = "received") =>
            new() { EventId = Guid.NewGuid(), EventType = type, Status = status, ReceivedAt = start.AddMinutes(minute) };
        var first = Event(0);
        var last = Event(1);
        _db.Context.MonitorEvents.AddRange(first, last, Event(-1), Event(2), Event(0, "other"), Event(1, status: "other"));
        await _db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.Context.ChangeTracker.Clear();
        var filtered = await repo.SearchMonitorEventsAsync("fixture", "received", start, start.AddMinutes(1));
        Assert.Equal(new[] { last.EventId, first.EventId }, filtered.Select(row => row.EventId));
        Assert.Equal(6, (await repo.SearchMonitorEventsAsync()).Count);
        Assert.Empty(_db.Context.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Duplicate_event_committed_between_lookup_and_save_keeps_first_payload_and_detaches_loser()
    {
        var repo = new MonitorEventRepository(_db.Context, NullLogger<MonitorEventRepository>.Instance);
        var id = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<IntegracaoControlIDContext>().UseSqlite(_db.Connection).Options;
        using var writer = new IntegracaoControlIDContext(options, _db.SensitiveDataProtector);
        // Interleave at the actual write boundary instead of relying on thread timing.
        void CommitOtherWriter(object? sender, SavingChangesEventArgs args)
        {
            _db.Context.SavingChanges -= CommitOtherWriter;
            writer.MonitorEvents.Add(new MonitorEventLocal { EventId = id, Payload = "first" });
            writer.SaveChanges();
        }
        _db.Context.SavingChanges += CommitOtherWriter;
        var duplicate = new MonitorEventLocal { EventId = id, Payload = "second" };
        Assert.False(await repo.TryAddSignedEventAsync(duplicate, TestContext.Current.CancellationToken));
        Assert.Equal(EntityState.Detached, _db.Context.Entry(duplicate).State);
        Assert.Equal("first", Assert.Single(await repo.GetAllMonitorEventsAsync()).Payload);
        Assert.True(await repo.TryAddSignedEventAsync(new MonitorEventLocal { EventId = Guid.NewGuid() },
            TestContext.Current.CancellationToken));
        Assert.Equal(2, await repo.CountMonitorEventsAsync());
    }

    [Fact]
    public async Task Deleting_one_command_twice_does_not_remove_the_other()
    {
        var repo = new PushCommandRepository(_db.Context, NullLogger<PushCommandRepository>.Instance);
        var first = await repo.AddPushCommandAsync(new PushCommandLocal { CommandId = Guid.NewGuid() });
        var other = await repo.AddPushCommandAsync(new PushCommandLocal { CommandId = Guid.NewGuid() });
        _db.Context.ChangeTracker.Clear();
        Assert.True(await repo.DeletePushCommandAsync(first.CommandId));
        Assert.False(await repo.DeletePushCommandAsync(first.CommandId));
        Assert.Equal(other.CommandId, Assert.Single(await repo.GetAllPushCommandsAsync()).CommandId);
    }
}
