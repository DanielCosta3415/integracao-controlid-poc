using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Push;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.Database;

public class PushCommandRepositoryTests
{
    [Fact]
    public async Task GetNextPendingCommandAsync_ReturnsOldestPendingCommand_ForTargetDeviceOrGlobalQueue()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);
        var olderGlobal = CreateCommand("global", string.Empty, DateTime.UtcNow.AddMinutes(-10), PushCommandStatuses.Queued);
        var newerTarget = CreateCommand("target", "device-1", DateTime.UtcNow.AddMinutes(-5), PushCommandStatuses.Queued);
        var otherDevice = CreateCommand("other", "device-2", DateTime.UtcNow.AddMinutes(-20), PushCommandStatuses.Queued);

        await repository.AddPushCommandAsync(otherDevice);
        await repository.AddPushCommandAsync(newerTarget);
        await repository.AddPushCommandAsync(olderGlobal);
        var historical = CreateCommand("legacy", "device-1", DateTime.UtcNow.AddMinutes(-60), PushCommandStatuses.Queued);
        historical.RawJson = "{\"status\":\"queued\"}";
        await repository.AddPushCommandAsync(historical);

        Assert.Null(await repository.ClaimNextPendingCommandForDeliveryAsync(null));
        var result = await repository.GetNextPendingCommandAsync("device-1");

        Assert.NotNull(result);
        Assert.Equal(olderGlobal.CommandId, result.CommandId);
        Assert.Equal("device-1", (await repository.ClaimNextPendingCommandForDeliveryAsync("device-1"))!.DeviceId);
        Assert.Equal(otherDevice.CommandId, (await repository.ClaimNextPendingCommandForDeliveryAsync("device-2"))!.CommandId);
    }

    [Fact]
    public async Task GetNextPendingCommandAsync_IgnoresAlreadyDeliveredCommands()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);
        var delivered = CreateCommand("delivered", "device-1", DateTime.UtcNow.AddMinutes(-10), "delivered");
        var pending = CreateCommand("pending", "device-1", DateTime.UtcNow.AddMinutes(-5), PushCommandStatuses.Queued);

        await repository.AddPushCommandAsync(delivered);
        await repository.AddPushCommandAsync(pending);

        var result = await repository.GetNextPendingCommandAsync("device-1");

        Assert.NotNull(result);
        Assert.Equal(pending.CommandId, result.CommandId);
    }

    [Fact]
    public async Task ClaimNextPendingCommandForDeliveryAsync_InterruptedReservationIsNotPolledAgain()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);
        var command = await repository.AddPushCommandAsync(CreateCommand("pending", "device-1", DateTime.UtcNow.AddMinutes(-5), PushCommandStatuses.Queued));

        var result = await repository.ClaimNextPendingCommandForDeliveryAsync("device-1");
        var secondResult = await repository.ClaimNextPendingCommandForDeliveryAsync("device-1");

        Assert.NotNull(result);
        Assert.Equal(command.CommandId, result.CommandId);
        Assert.Equal(PushCommandStatuses.Reserved, result.Status);
        Assert.NotNull(result.UpdatedAt);
        Assert.Null(secondResult);
    }

    [Fact]
    public async Task SearchPushCommandsAsync_FiltersByStatusAndPeriod()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);
        var now = DateTime.UtcNow;
        var pending = CreateCommand("pending", "device-1", now.AddMinutes(-5), "pending");
        var completed = CreateCommand("completed", "device-1", now.AddMinutes(-1), "completed");

        await repository.AddPushCommandAsync(pending);
        await repository.AddPushCommandAsync(completed);

        var result = await repository.SearchPushCommandsAsync(
            status: "completed",
            startDate: now.AddMinutes(-2),
            endDate: now.AddMinutes(2));

        var item = Assert.Single(result);
        Assert.Equal(completed.CommandId, item.CommandId);
    }

    [Fact]
    public async Task GetAllPushCommandsAsync_AppliesDefaultListLimit()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);

        for (var i = 0; i < LocalDataQueryLimits.DefaultListLimit + 5; i++)
        {
            await repository.AddPushCommandAsync(CreateCommand("item-" + i, "device-1", DateTime.UtcNow.AddMinutes(i), "completed"));
        }

        var result = await repository.GetAllPushCommandsAsync();

        Assert.Equal(LocalDataQueryLimits.DefaultListLimit, result.Count);
    }

    [Fact]
    public async Task CountPendingPushCommandsAsync_CountsOnlyPendingCommands()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);

        await repository.AddPushCommandAsync(CreateCommand("pending-1", "device-1", DateTime.UtcNow.AddMinutes(-3), PushCommandStatuses.Queued));
        await repository.AddPushCommandAsync(CreateCommand("completed", "device-1", DateTime.UtcNow.AddMinutes(-2), "completed"));
        await repository.AddPushCommandAsync(CreateCommand("pending-2", "device-2", DateTime.UtcNow.AddMinutes(-1), PushCommandStatuses.Queued));

        var result = await repository.CountPendingPushCommandsAsync();

        Assert.Equal(2, result);
    }

    [Fact]
    public async Task DeletePushCommandsOlderThanAsync_RemovesOnlyCommandsBeforeCutoff()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);
        var oldCommand = await repository.AddPushCommandAsync(CreateCommand("old", "device-1", DateTime.UtcNow.AddDays(-10), "completed"));
        oldCommand.ReceivedAt = DateTime.UtcNow.AddDays(-10);
        await repository.UpdatePushCommandAsync(oldCommand);
        var recentCommand = await repository.AddPushCommandAsync(CreateCommand("recent", "device-1", DateTime.UtcNow, "completed"));
        var cutoff = DateTime.UtcNow.AddDays(-5);
        var kept = new List<Guid>();
        foreach (var status in new[] { "pending", "queued", "reserved", "delivery_uncertain", "delivered", "unknown", "completed", "received" })
        {
            var command = CreateCommand(status, "device-1", cutoff.AddDays(-1), status);
            command.UpdatedAt = status == "completed" ? cutoff : null;
            await repository.AddPushCommandAsync(command);
            command.ReceivedAt = status == "received" ? cutoff : cutoff.AddDays(-1);
            await repository.UpdatePushCommandAsync(command);
            kept.Add(command.CommandId);
        }

        var removedCount = await repository.DeletePushCommandsOlderThanAsync(cutoff);

        Assert.Equal(1, removedCount);
        Assert.Null(await repository.GetPushCommandByIdAsync(oldCommand.CommandId));
        Assert.NotNull(await repository.GetPushCommandByIdAsync(recentCommand.CommandId));
        foreach (var id in kept)
            Assert.NotNull(await repository.GetPushCommandByIdAsync(id));
    }

    private static PushCommandRepository CreateRepository(SqliteTestDatabase database)
    {
        return new PushCommandRepository(database.Context, NullLogger<PushCommandRepository>.Instance);
    }

    private static PushCommandLocal CreateCommand(string type, string deviceId, DateTime createdAt, string status)
    {
        return new PushCommandLocal
        {
            CommandId = Guid.NewGuid(),
            CommandType = type,
            DeviceId = deviceId,
            UserId = string.Empty,
            Payload = "{\"type\":\"" + type + "\"}",
            RawJson = status == PushCommandStatuses.Queued ? "push-queue:v2" : "{\"type\":\"" + type + "\"}",
            Status = status,
            CreatedAt = createdAt
        };
    }
}
