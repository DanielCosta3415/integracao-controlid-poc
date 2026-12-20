using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Push;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Push;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using Integracao.ControlID.PoC.Data;

namespace Integracao.ControlID.PoC.Tests.Services.Push;

public class PushCommandWorkflowServiceTests
{
    [Fact]
    public async Task Snapshot_preserves_uncertain_delivery_and_isolates_late_result()
    {
        using var database = new FileSqliteTestDatabase();
        var id = Guid.NewGuid();
        static PushCommandWorkflowService Workflow(IntegracaoControlIDContext context) =>
            new(new PushCommandRepository(context, NullLogger<PushCommandRepository>.Instance),
                NullLogger<PushCommandWorkflowService>.Instance);
        await using (var source = database.CreateContext())
        {
            var workflow = Workflow(source);
            Assert.True((await workflow.QueueOnceAsync(new() { DeviceId = "fixture", Payload = "{}" }, id))!.IsQueued);
            Assert.Equal(id, (await workflow.DeliverNextAsync("fixture"))!.CommandId);
        }

        var snapshot = database.DatabasePath + ".snapshot";
        SqliteMaintenanceCommand.Snapshot(database.DatabasePath, snapshot);
        var options = new DbContextOptionsBuilder<IntegracaoControlIDContext>()
            .UseSqlite($"Data Source={snapshot};Mode=ReadWrite;Pooling=False").Options;
        await using var restored = new IntegracaoControlIDContext(options, TestDataProtection.CreateSensitiveDataProtector());
        var recovery = Workflow(restored);
        Assert.Null(await recovery.DeliverNextAsync("fixture"));
        Assert.Null(await recovery.QueueOnceAsync(new() { DeviceId = "fixture" }, id));
        var confirmed = await recovery.StoreResultAsync(id, "{}", "fixture", "", "completed");
        Assert.Equal(PushCommandStatuses.Completed, confirmed!.Status);
        Assert.Equal("{}", confirmed.Payload);
        Assert.Null(await recovery.DeliverNextAsync("fixture"));
        await using var original = database.CreateContext();
        Assert.Equal(PushCommandStatuses.DeliveryUncertain, (await Workflow(original).GetByIdAsync(id))!.Status);
    }

    [Fact]
    public async Task QueueOnce_independent_connections_preserve_one_destination_and_one_delivery()
    {
        using var database = new FileSqliteTestDatabase();
        var id = Guid.NewGuid();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<PushQueueResult?> Submit(string destination)
        {
            await using var context = database.CreateContext();
            var service = new PushCommandWorkflowService(
                new PushCommandRepository(context, NullLogger<PushCommandRepository>.Instance),
                NullLogger<PushCommandWorkflowService>.Instance);
            await start.Task.WaitAsync(TestContext.Current.CancellationToken);
            return await service.QueueOnceAsync(new() { DeviceId = destination, Payload = "{}" }, id);
        }

        var a = Submit("fixture-a");
        var b = Submit("fixture-b");
        start.SetResult();
        var results = await Task.WhenAll(a, b);
        var winner = Assert.Single(results, result => result != null)!.Command!;
        Assert.Equal(id, winner.CommandId);
        var other = winner.DeviceId == "fixture-a" ? "fixture-b" : "fixture-a";
        await using var reopened = database.CreateContext();
        var workflow = new PushCommandWorkflowService(
            new PushCommandRepository(reopened, NullLogger<PushCommandRepository>.Instance),
            NullLogger<PushCommandWorkflowService>.Instance);
        Assert.Equal(1, await workflow.CountAsync());
        Assert.Null(await workflow.DeliverNextAsync(other));
        Assert.Equal(id, (await workflow.DeliverNextAsync(winner.DeviceId))!.CommandId);
        Assert.Null(await workflow.DeliverNextAsync(winner.DeviceId));
    }

    [Theory]
    [InlineData(PushCommandStatuses.Queued)]
    [InlineData(PushCommandStatuses.Reserved)]
    [InlineData(PushCommandStatuses.DeliveryUncertain)]
    [InlineData(PushCommandStatuses.Completed)]
    [InlineData(PushCommandStatuses.Failed)]
    public async Task QueueOnce_reopening_store_preserves_original_and_never_replays_delivery(string state)
    {
        using var database = new FileSqliteTestDatabase();
        var id = Guid.NewGuid();
        var input = new PushQueueCommandViewModel { DeviceId = "fixture", Payload = "{}" };
        await using (var db = database.CreateContext())
        {
            var repository = new PushCommandRepository(db, NullLogger<PushCommandRepository>.Instance);
            var service = new PushCommandWorkflowService(repository, NullLogger<PushCommandWorkflowService>.Instance);
            Assert.True((await service.QueueOnceAsync(input, id))!.IsQueued);
            if (state == PushCommandStatuses.Reserved)
                Assert.NotNull(await repository.ClaimNextPendingCommandForDeliveryAsync("fixture"));
            else if (state != PushCommandStatuses.Queued)
            {
                Assert.NotNull(await service.DeliverNextAsync("fixture"));
                if (state != PushCommandStatuses.DeliveryUncertain)
                    Assert.NotNull(await service.StoreResultAsync(id, "{}", "fixture", "", state));
            }
        }

        await using var reopened = database.CreateContext();
        var workflow = new PushCommandWorkflowService(
            new PushCommandRepository(reopened, NullLogger<PushCommandRepository>.Instance),
            NullLogger<PushCommandWorkflowService>.Instance);
        Assert.Null(await workflow.QueueOnceAsync(input, id));
        Assert.Null(await workflow.QueueOnceAsync(new() { DeviceId = "other" }, id));
        var original = Assert.Single(await workflow.GetAllAsync());
        Assert.Equal(state, original.Status);
        Assert.Equal("fixture", original.DeviceId);
        Assert.Equal("{}", original.Payload);
        Assert.Null(await workflow.DeliverNextAsync("other"));
        if (state == PushCommandStatuses.Queued)
            Assert.Equal(id, (await workflow.DeliverNextAsync("fixture"))!.CommandId);
        Assert.Null(await workflow.DeliverNextAsync("fixture"));
        if (state == PushCommandStatuses.DeliveryUncertain)
        {
            Assert.Null(await workflow.StoreResultAsync(id, "{}", "other", "", "completed"));
            Assert.NotNull(await workflow.StoreResultAsync(id, "{}", "fixture", "", "completed"));
        }
    }

    [Theory]
    [InlineData(null, PushCommandStatuses.Completed)]
    [InlineData("", PushCommandStatuses.Completed)]
    [InlineData("  ", PushCommandStatuses.Completed)]
    [InlineData(" Completed ", PushCommandStatuses.Completed)]
    [InlineData("SUCCESS", PushCommandStatuses.Completed)]
    [InlineData("Failed", PushCommandStatuses.Failed)]
    [InlineData(" error ", PushCommandStatuses.Failed)]
    [InlineData("FAIL", PushCommandStatuses.Failed)]
    [InlineData("queued", null)]
    [InlineData("delivery_uncertain", null)]
    public void NormalizeResultStatus_AcceptsOnlyTerminalAliasesOrTheLegacyDefault(string? status, string? expected)
    {
        Assert.Equal(expected, PushCommandWorkflowService.NormalizeResultStatus(status));
    }

    [Fact]
    public void Rejection_without_diagnostics_provides_a_safe_message()
    {
        var result = new PushQueueResult(false, null, null);
        Assert.Equal("Não foi possível enfileirar o comando.", result.RejectionMessage);
    }

    [Fact]
    public async Task Legacy_nested_data_keeps_the_envelope_separate_from_the_payload()
    {
        using var database = new SqliteTestDatabase();
        const string body = """{"event":"fixture","data":{"value":42}}""";
        var result = await CreateService(database).StoreLegacyEventAsync(body);
        Assert.NotNull(result);
        Assert.Equal(body, result.RawJson);
        Assert.Equal("""{"value":42}""", result.Payload);
    }

    [Fact]
    public async Task QueueAsync_RejectsInvalidJsonWithoutPersisting()
    {
        using var database = new SqliteTestDatabase();
        var service = CreateService(database);

        var result = await service.QueueAsync(new PushQueueCommandViewModel
        {
            DeviceId = "device-1",
            CommandType = "custom",
            Payload = "{invalid"
        });

        Assert.False(result.IsQueued);
        Assert.Null(result.Command);
        Assert.Empty(await CreateRepository(database).GetAllPushCommandsAsync());
    }

    [Fact]
    public async Task StoreLegacyEventAsync_ExtractsKnownJsonFields()
    {
        using var database = new SqliteTestDatabase();
        var service = CreateService(database);

        var command = await service.StoreLegacyEventAsync(
            """
            {
              "event": "door_open",
              "status": "received",
              "device_id": "device-1",
              "user_id": "42",
              "payload": { "door": 1 }
            }
            """);

        Assert.NotNull(command);
        Assert.Equal("door_open", command.CommandType);
        Assert.Equal("received", command.Status);
        Assert.Equal("device-1", command.DeviceId);
        Assert.Equal("42", command.UserId);
        Assert.Equal("{ \"door\": 1 }", command.Payload);
        Assert.Contains("\"event\": \"door_open\"", command.RawJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoreResultAsync_RequiresOriginAndDeliveryAndKeepsFirstTerminalResult()
    {
        using var database = new SqliteTestDatabase();
        var service = CreateService(database);
        var queued = await service.QueueAsync(new PushQueueCommandViewModel
        {
            DeviceId = "device-1",
            CommandType = "custom",
            Payload = "{\"open\":true}"
        });

        var commandId = queued.Command!.CommandId;
        Assert.Null(await service.StoreResultAsync(commandId, "{}", "device-1", "", null));
        Assert.NotNull(await service.DeliverNextAsync("device-1"));
        Assert.Null(await service.StoreResultAsync(commandId, "{}", "device-2", "", null));
        Assert.Null(await service.StoreResultAsync(commandId, "{}", "device-1", "", "pending"));

        var result = await service.StoreResultAsync(
            commandId,
            "{\"ok\":true}",
            "device-1",
            "42",
            null);

        Assert.NotNull(result);
        Assert.Equal(commandId, result.CommandId);
        Assert.Equal(PushCommandStatuses.Completed, result.Status);
        Assert.Equal("{\"open\":true}", result.Payload);
        Assert.Equal("push-queue:v2\n{\"ok\":true}", result.RawJson);
        Assert.NotNull(result.UpdatedAt);
        Assert.Equal(result.UpdatedAt, (await service.StoreResultAsync(commandId, "{\"ok\":true}", "device-1", "42", null))!.UpdatedAt);
        Assert.Null(await service.StoreResultAsync(commandId, "{\"ok\":false}", "device-1", "42", "failed"));
        Assert.Null(await service.StoreResultAsync(Guid.NewGuid(), "{}", "device-1", "", null));
        Assert.Single(await service.GetAllAsync());
    }

    [Fact]
    public async Task DeliverNextAsync_ClaimsSinglePendingCommandOnceAcrossConcurrentPolls()
    {
        using var database = new FileSqliteTestDatabase();
        var commandId = Guid.NewGuid();
        await using (var setupContext = database.CreateContext())
        {
            var repository = new PushCommandRepository(setupContext, NullLogger<PushCommandRepository>.Instance);
            await repository.AddPushCommandAsync(new PushCommandLocal
            {
                CommandId = commandId,
                CommandType = "custom",
                DeviceId = "device-1",
                UserId = string.Empty,
                Payload = "{\"open\":true}",
                RawJson = "push-queue:v2",
                Status = PushCommandStatuses.Queued,
                CreatedAt = DateTime.UtcNow.AddMinutes(-1)
            });
        }

        var pollTasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () =>
            {
                await using var context = database.CreateContext();
                var service = new PushCommandWorkflowService(
                    new PushCommandRepository(context, NullLogger<PushCommandRepository>.Instance),
                    NullLogger<PushCommandWorkflowService>.Instance);

                return await service.DeliverNextAsync("device-1");
            }))
            .ToArray();

        var results = await Task.WhenAll(pollTasks);

        var delivered = Assert.Single(results, result => result != null);
        Assert.Equal(commandId, delivered!.CommandId);
        Assert.Equal(PushCommandStatuses.DeliveryUncertain, delivered.Status);

        await using var verificationContext = database.CreateContext();
        var verificationRepository = new PushCommandRepository(verificationContext, NullLogger<PushCommandRepository>.Instance);
        var persisted = await verificationRepository.GetPushCommandByIdAsync(commandId);
        Assert.NotNull(persisted);
        Assert.Equal(PushCommandStatuses.DeliveryUncertain, persisted.Status);
        Assert.Equal(0, await verificationRepository.CountPendingPushCommandsAsync());
    }

    [Fact]
    public async Task StoreLegacyEventAsync_ConcurrentFirstWritesReturnSameImmutableEvent()
    {
        using var database = new FileSqliteTestDatabase();
        var eventId = Guid.NewGuid();
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await using var context = database.CreateContext();
            var service = new PushCommandWorkflowService(
                new PushCommandRepository(context, NullLogger<PushCommandRepository>.Instance),
                NullLogger<PushCommandWorkflowService>.Instance);
            return await service.StoreLegacyEventAsync("{\"status\":\"queued\"}", eventId);
        }));

        var results = await Task.WhenAll(tasks);

        Assert.All(results, result =>
        {
            Assert.NotNull(result);
            Assert.Equal(eventId, result.CommandId);
            Assert.Equal(PushCommandStatuses.Received, result.Status);
        });
        await using var verification = database.CreateContext();
        Assert.Single(verification.PushCommands);
    }

    [Fact]
    public async Task StoreResultAsync_ConcurrentDivergentReportsKeepOneTerminalResult()
    {
        using var database = new FileSqliteTestDatabase();
        Guid id;
        await using (var setup = database.CreateContext())
        {
            var service = new PushCommandWorkflowService(
                new PushCommandRepository(setup, NullLogger<PushCommandRepository>.Instance),
                NullLogger<PushCommandWorkflowService>.Instance);
            var queued = await service.QueueAsync(new PushQueueCommandViewModel { DeviceId = "device-1" });
            id = queued.Command!.CommandId;
            Assert.NotNull(await service.DeliverNextAsync("device-1"));
        }

        var reports = new[] { ("completed", "{\"a\":1}"), ("failed", "{\"b\":2}") };
        var results = await Task.WhenAll(reports.Select(report => Task.Run(async () =>
        {
            await using var context = database.CreateContext();
            var service = new PushCommandWorkflowService(
                new PushCommandRepository(context, NullLogger<PushCommandRepository>.Instance),
                NullLogger<PushCommandWorkflowService>.Instance);
            return await service.StoreResultAsync(id, report.Item2, "device-1", "", report.Item1);
        })));

        var winner = Assert.Single(results, result => result != null);
        await using var verification = database.CreateContext();
        var persisted = Assert.Single(verification.PushCommands);
        Assert.Equal(winner!.Status, persisted.Status);
        Assert.Equal(winner.RawJson, persisted.RawJson);
    }

    private static PushCommandWorkflowService CreateService(SqliteTestDatabase database)
    {
        return new PushCommandWorkflowService(
            CreateRepository(database),
            NullLogger<PushCommandWorkflowService>.Instance);
    }

    private static PushCommandRepository CreateRepository(SqliteTestDatabase database)
    {
        return new PushCommandRepository(database.Context, NullLogger<PushCommandRepository>.Instance);
    }
}
