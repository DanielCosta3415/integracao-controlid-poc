using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Monitor;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Data;

public sealed class MonitorEventJourneyTests
{
    private static MonitorEvent Sample() => new()
    {
        EventId = Guid.NewGuid(),
        EventType = "fixture",
        DeviceId = "device-test",
        UserId = "user-test",
        ReceivedAt = DateTime.UnixEpoch,
        RawJson = """{"kind":"test"}""",
        Payload = "synthetic-body",
        Notes = "received",
        SourceIp = "192.0.2.1"
    };

    [Fact]
    public void Mapping_preserves_event_fields_without_copying_network_origin()
    {
        var input = Sample();
        var local = input.ToLocal();
        Assert.Equal(input.Notes, local.Status);
        var output = local.ToApi();
        Assert.Equal(input.EventId, output.EventId);
        Assert.Equal(input.ReceivedAt, output.ReceivedAt);
        Assert.Equal(input.EventType, output.EventType);
        Assert.Equal(input.DeviceId, output.DeviceId);
        Assert.Equal(input.UserId, output.UserId);
        Assert.Equal(input.Payload, output.Payload);
        Assert.Equal(input.RawJson, output.RawJson);
        Assert.Equal(input.Notes, output.Notes);
        Assert.Empty(output.SourceIp);
    }

    [Fact]
    public void Missing_identity_and_time_are_generated_without_mutating_input()
    {
        var input = new MonitorEvent();
        var start = DateTime.UtcNow;
        var first = input.ToLocal();
        Assert.InRange(first.ReceivedAt, start, DateTime.UtcNow);
        Assert.Equal(DateTimeKind.Utc, first.ReceivedAt.Kind);
        Assert.NotEqual(Guid.Empty, first.EventId);
        Assert.NotEqual(first.EventId, input.ToLocal().EventId);
        Assert.Equal(Guid.Empty, input.EventId);
        Assert.Equal(default, input.ReceivedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handler_persists_receipt_time_and_reports_duplicate_without_overwriting(bool suppliedId)
    {
        using var db = new SqliteTestDatabase();
        var repository = new MonitorEventRepository(db.Context, NullLogger<MonitorEventRepository>.Instance);
        var logger = new EventLog();
        var handler = new MonitorEventHandler(repository, logger);
        var input = Sample();
        if (!suppliedId)
            input.EventId = Guid.Empty;

        var start = DateTime.UtcNow;
        await handler.HandleMonitorEventAsync(input);
        db.Context.ChangeTracker.Clear();
        var ct = TestContext.Current.CancellationToken;
        var saved = await db.Context.MonitorEvents.AsNoTracking().SingleAsync(ct);
        Assert.InRange(saved.ReceivedAt, start, DateTime.UtcNow);
        Assert.NotEqual(Guid.Empty, saved.EventId);
        if (suppliedId)
            Assert.Equal(input.EventId, saved.EventId);
        Assert.Equal(input.RawJson, saved.RawJson);
        Assert.Equal(input.Payload, saved.Payload);
        Assert.Equal(input.Notes, saved.Status);
        Assert.Equal(input.DeviceId, saved.DeviceId);
        Assert.Equal(input.UserId, saved.UserId);
        Assert.Equal(input.EventType, saved.EventType);

        input.EventId = saved.EventId;
        input.Payload = "replacement";
        Exception? persistenceFailure = null;
        db.Context.SaveChangesFailed += (_, args) => persistenceFailure = args.Exception;
        await handler.HandleMonitorEventAsync(input);
        db.Context.ChangeTracker.Clear();
        var unchanged = await db.Context.MonitorEvents.AsNoTracking().SingleAsync(ct);
        Assert.Equal(saved.Payload, unchanged.Payload);
        Assert.Null(Assert.Single(logger.Errors));
        Assert.Contains(nameof(DbUpdateException), logger.Messages.Last());
        Assert.Equal(2, logger.Messages.Count);
        Assert.All(logger.Messages, message =>
        {
            Assert.Contains(saved.EventId.ToString(), message);
            Assert.DoesNotContain(input.DeviceId, message);
            Assert.DoesNotContain(input.EventType, message);
            Assert.DoesNotContain(input.UserId, message);
            Assert.DoesNotContain(saved.Payload, message);
        });
        var update = Assert.IsType<DbUpdateException>(persistenceFailure);
        Assert.Equal(19, Assert.IsType<Microsoft.Data.Sqlite.SqliteException>(update.InnerException).SqliteErrorCode);
        Assert.Equal(saved.EventId, Assert.IsType<Models.Database.MonitorEventLocal>(Assert.Single(update.Entries).Entity).EventId);
    }

    private sealed class EventLog : ILogger<MonitorEventHandler>
    {
        public List<Exception?> Errors { get; } = [];
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            if (level == LogLevel.Error)
                Errors.Add(exception);
        }
    }
}
