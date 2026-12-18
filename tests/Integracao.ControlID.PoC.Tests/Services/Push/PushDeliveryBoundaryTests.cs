using System.Net;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Push;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.Push;

public sealed class PushDeliveryBoundaryTests
{
    [Theory]
    [InlineData(null, true, null)]
    [InlineData("192.0.2.1", false, null)]
    [InlineData("::ffff:192.0.2.1", true, "fixture")]
    [InlineData("192.0.2.2", true, null)]
    public void Origin_RequiresConfiguredPeerRegardlessOfClaim(string? ip, bool configured, string? expected)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = ip == null ? null : IPAddress.Parse(ip);
        http.Request.QueryString = new QueryString("?device_id=fixture");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Push:Origins:0:RemoteIp"] = "192.0.2.1",
            ["Push:Origins:0:DeviceId"] = "fixture"
        }).Build();

        Assert.Equal(expected, PushIngressOrigin.Resolve(http.Request, configured ? config : null));
    }

    [Theory]
    [InlineData("?device_id=a&deviceid=b", false)]
    [InlineData("?device_id=a&deviceid=a", true)]
    [InlineData("?deviceid=a&deviceid=a", false)]
    [InlineData("?device_id=%20", false)]
    public void Claim_RejectsEmptyRepeatedOrConflictingIdentifiers(string query, bool valid)
    {
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString(query);
        Assert.Equal(valid, PushIngressOrigin.TryReadDeviceClaim(http.Request, out var claim));
        if (valid)
            Assert.Equal("a", claim);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task BlankPayload_DoesNotCreateWork(string payload)
    {
        using var db = new SqliteTestDatabase();
        var service = CreateService(db);
        var result = await service.QueueAsync(new() { Payload = payload, DeviceId = "fixture", CommandType = "custom" });
        Assert.False(result.IsQueued);
        Assert.Equal(0, await service.CountAsync());
    }

    [Fact]
    public async Task LostReservation_NeverReturnsCommandWithoutDeliveryTransition()
    {
        using var db = new SqliteTestDatabase();
        var service = CreateService(db);
        var queued = await service.QueueAsync(new() { Payload = "{}", DeviceId = "fixture", CommandType = "custom" });
        Assert.NotNull(queued.Command);
        db.Context.ChangeTracker.Clear();
        // Reproduce a competing state change after reservation but before publishing the command.
        await db.Context.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TRIGGER change_after_claim AFTER UPDATE ON PushCommands
            WHEN NEW.Status = 'reserved'
            BEGIN
                UPDATE PushCommands SET Status = 'failed' WHERE CommandId = NEW.CommandId;
            END;
            """, TestContext.Current.CancellationToken);

        Assert.Null(await service.DeliverNextAsync("fixture"));
        Assert.Null(await service.DeliverNextAsync("fixture"));
        var saved = await service.GetByIdAsync(queued.Command.CommandId);
        Assert.NotNull(saved);
        Assert.Equal(PushCommandStatuses.Failed, saved.Status);
        Assert.Equal(1, await service.CountAsync());
    }

    private static PushCommandWorkflowService CreateService(SqliteTestDatabase db) =>
        new(new PushCommandRepository(db.Context, NullLogger<PushCommandRepository>.Instance),
            NullLogger<PushCommandWorkflowService>.Instance);
}
