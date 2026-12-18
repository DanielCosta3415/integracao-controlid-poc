using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Push;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.Database;

public sealed class PushClaimContentionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostReservation_RereadsQueueWithoutClaimingAnotherDevicesCommand(bool hasNext)
    {
        using var db = new SqliteTestDatabase();
        var token = TestContext.Current.CancellationToken;
        var repository = new PushCommandRepository(db.Context, NullLogger<PushCommandRepository>.Instance);
        static PushCommandLocal Queued(string device, int minute) => new()
        {
            CommandId = Guid.NewGuid(),
            DeviceId = device,
            CreatedAt = DateTime.UnixEpoch.AddMinutes(minute),
            RawJson = PushCommandStatuses.QueueOrigin,
            Status = PushCommandStatuses.Queued
        };
        var first = Queued("", 0);
        var other = Queued("other", 1);
        var next = Queued("local", 2);
        db.Context.PushCommands.AddRange(first, other);
        if (hasNext)
            db.Context.PushCommands.Add(next);
        await db.Context.SaveChangesAsync(token);
        db.Context.ChangeTracker.Clear();

        // Simulate the competing reservation between SELECT and UPDATE, without scheduling races.
        await db.Context.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TRIGGER competing_claim BEFORE UPDATE ON PushCommands
            WHEN OLD.DeviceId = '' AND NEW.DeviceId = 'local'
            BEGIN
                UPDATE PushCommands SET DeviceId = 'peer', Status = 'reserved'
                WHERE CommandId = OLD.CommandId;
                SELECT RAISE(IGNORE);
            END;
            """, token);

        var claimed = await repository.ClaimNextPendingCommandForDeliveryAsync("local");

        if (hasNext)
        {
            Assert.NotNull(claimed);
            Assert.Equal(next.CommandId, claimed.CommandId);
            Assert.Equal(PushCommandStatuses.Reserved, claimed.Status);
        }
        else
            Assert.Null(claimed);
        var rows = await db.Context.PushCommands.AsNoTracking().ToDictionaryAsync(x => x.CommandId, token);
        Assert.Equal("peer", rows[first.CommandId].DeviceId);
        Assert.Equal(PushCommandStatuses.Reserved, rows[first.CommandId].Status);
        Assert.Equal(PushCommandStatuses.Queued, rows[other.CommandId].Status);
        Assert.Equal("other", rows[other.CommandId].DeviceId);
    }
}
