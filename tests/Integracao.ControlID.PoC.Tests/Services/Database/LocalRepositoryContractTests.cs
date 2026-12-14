using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.Database;

public sealed class LocalRepositoryContractTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();
    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Session_selection_is_device_scoped_and_cleanup_preserves_valid_rows()
    {
        var repo = new SessionRepository(_db.Context, NullLogger<SessionRepository>.Instance);
        var now = DateTime.UtcNow;
        var first = await repo.AddSessionAsync(new SessionLocal { Username = "alpha", DeviceAddress = "a", IsActive = true });
        var second = await repo.AddSessionAsync(new SessionLocal { Username = "alpha", DeviceAddress = "a", IsActive = true });
        var other = await repo.AddSessionAsync(new SessionLocal { Username = "beta", DeviceAddress = "b", IsActive = true, ExpiresAt = now.AddDays(1) });
        var expired = await repo.AddSessionAsync(new SessionLocal { Username = "old", DeviceAddress = "c", IsActive = true, ExpiresAt = now.AddDays(-1) });
        first.CreatedAt = now.AddHours(-1);
        Assert.True(await repo.UpdateSessionAsync(first));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(second.Id, (await repo.GetActiveSessionForDeviceAsync("a"))?.Id);
        Assert.Equal(new[] { second.Id, first.Id }, (await repo.GetSessionsByUsernameAsync("alpha")).Select(s => s.Id));
        Assert.True(await repo.DeactivateSessionAsync(second.Id));
        Assert.Equal(first.Id, (await repo.GetActiveSessionForDeviceAsync("a"))?.Id);
        Assert.DoesNotContain(await repo.GetActiveSessionsAsync(), s => s.Id == second.Id);
        Assert.Equal(2, await repo.CleanupInactiveSessionsAsync());
        _db.Context.ChangeTracker.Clear();
        Assert.Null(await repo.GetSessionByIdAsync(expired.Id));
        Assert.False(await repo.DeactivateSessionAsync(second.Id));
        Assert.Equal(new[] { other.Id, first.Id }, (await repo.GetAllSessionsAsync()).Select(s => s.Id));
        Assert.Equal(0, await repo.CleanupInactiveSessionsAsync());
        Assert.True(await repo.DeleteSessionAsync(first.Id));
        Assert.False(await repo.DeleteSessionAsync(first.Id));
        Assert.Null(await repo.GetActiveSessionForDeviceAsync("a"));
    }

    [Fact]
    public async Task Log_filters_are_inclusive_composable_and_reject_invalid_event_codes()
    {
        var repo = new AccessLogRepository(_db.Context, NullLogger<AccessLogRepository>.Instance);
        var start = DateTime.UnixEpoch.AddDays(10);
        Task<AccessLogLocal> Add(int minute, long user = 1, long device = 2, int code = 7) =>
            repo.AddAccessLogAsync(new AccessLogLocal { Time = start.AddMinutes(minute), UserId = user, DeviceId = device, Event = code });
        var first = await Add(0);
        var last = await Add(1);
        await Add(-1);
        var latest = await Add(2);
        await Add(0, user: 3);
        await Add(0, device: 4);
        await Add(0, code: 8);
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(latest.Id, (await repo.GetAllAccessLogsAsync()).First().Id);
        var filtered = await repo.SearchAccessLogsAsync(1, "7", 2, start, start.AddMinutes(1));
        Assert.Equal(new[] { last.Id, first.Id }, filtered.Select(item => item.Id));
        Assert.Empty(await repo.SearchAccessLogsAsync(eventCode: "invalid"));
        Assert.Equal(7, (await repo.SearchAccessLogsAsync()).Count);
        Assert.Empty(_db.Context.ChangeTracker.Entries<AccessLogLocal>());
        first.Info = "alterado";
        Assert.True(await repo.UpdateAccessLogAsync(first));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("alterado", (await repo.GetAccessLogByIdAsync(first.Id))?.Info);
        Assert.True(await repo.DeleteAccessLogAsync(first.Id));
        Assert.False(await repo.DeleteAccessLogAsync(first.Id));
        Assert.Null(await repo.GetAccessLogByIdAsync(first.Id));
    }

    [Fact]
    public async Task History_filters_include_both_boundaries_and_protect_unrelated_entries()
    {
        var repo = new ChangeLogRepository(_db.Context, NullLogger<ChangeLogRepository>.Instance);
        var start = DateTime.UnixEpoch;
        var entry = await repo.AddChangeLogAsync(new ChangeLogLocal
        {
            OperationType = "update",
            TableName = "groups",
            PerformedBy = "fixture"
        });
        var other = await repo.AddChangeLogAsync(new ChangeLogLocal
        {
            OperationType = "insert",
            TableName = "users",
            PerformedBy = "other"
        });
        entry.Timestamp = start;
        Assert.True(await repo.UpdateChangeLogAsync(entry));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(start, (await repo.GetChangeLogByIdAsync(entry.Id))?.Timestamp);
        Assert.Equal(new[] { other.Id, entry.Id }, (await repo.GetAllChangeLogsAsync()).Select(c => c.Id));
        Assert.Equal(2, (await repo.SearchChangeLogsAsync()).Count);
        Assert.Equal(entry.Id, Assert.Single(await repo.SearchChangeLogsAsync("update", "groups", "fixture", start, start)).Id);
        Assert.Empty(await repo.SearchChangeLogsAsync("update", "users"));
        Assert.Empty(await repo.SearchChangeLogsAsync("insert", performedBy: "fixture"));
        Assert.True(await repo.DeleteChangeLogAsync(entry.Id));
        Assert.False(await repo.DeleteChangeLogAsync(entry.Id));
        Assert.Equal(other.Id, Assert.Single(await repo.GetAllChangeLogsAsync()).Id);
    }

    [Fact]
    public async Task Synthetic_templates_are_filtered_by_owner_and_type_without_cross_user_updates()
    {
        var repo = new BiometricTemplateRepository(_db.Context, NullLogger<BiometricTemplateRepository>.Instance);
        var first = await repo.AddTemplateAsync(new BiometricTemplateLocal { UserId = 10, Type = 1, Template = "fixture-a" });
        var other = await repo.AddTemplateAsync(new BiometricTemplateLocal { UserId = 20, Type = 2, Template = "fixture-b" });
        _db.Context.ChangeTracker.Clear();
        Assert.Equal(new[] { first.Id, other.Id }, (await repo.GetAllTemplatesAsync()).Select(t => t.Id));
        Assert.Equal(first.Id, Assert.Single(await repo.GetTemplatesByUserIdAsync(10)).Id);
        Assert.Equal(other.Id, Assert.Single(await repo.SearchTemplatesAsync("2")).Id);
        Assert.Empty(await repo.SearchTemplatesAsync("invalid"));
        Assert.Equal(2, (await repo.SearchTemplatesAsync(" ")).Count);
        Assert.Empty(_db.Context.ChangeTracker.Entries<BiometricTemplateLocal>());
        first.Template = "changed";
        Assert.True(await repo.UpdateTemplateAsync(first));
        _db.Context.ChangeTracker.Clear();
        Assert.Equal("changed", (await repo.GetTemplateByIdAsync(first.Id))?.Template);
        Assert.True(await repo.DeleteTemplateAsync(first.Id));
        Assert.False(await repo.DeleteTemplateAsync(first.Id));
        Assert.Equal("fixture-b", (await repo.GetTemplateByIdAsync(other.Id))?.Template);
    }
}
