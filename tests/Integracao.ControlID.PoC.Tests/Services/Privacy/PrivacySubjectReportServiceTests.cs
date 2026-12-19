using System.Text.Json;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Privacy;
using Integracao.ControlID.PoC.Tests.TestSupport;

namespace Integracao.ControlID.PoC.Tests.Services.Privacy;

public class PrivacySubjectReportServiceTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ReadCounts_preserves_column_order_and_defaults_only_when_no_row_exists(int rows)
    {
        using var database = new SqliteTestDatabase();
        await using var command = database.Connection.CreateCommand();
        command.CommandText = "SELECT 1,2,3,4,5,6,7,8 LIMIT @rows";
        command.Parameters.AddWithValue("@rows", rows);
        var token = TestContext.Current.CancellationToken;
        await using var reader = await command.ExecuteReaderAsync(token);
        var counts = await PrivacySubjectReportService.ReadCountsAsync(reader, token);
        Assert.Equal(new PrivacySubjectReportService.RelatedRecordCounts(
            rows, 2 * rows, 3 * rows, 4 * rows, 5 * rows, 6 * rows, 7 * rows, 8 * rows), counts);
        Assert.False(reader.IsClosed);
    }

    [Fact]
    public async Task BuildReportAsync_ReturnsCountsWithoutSensitivePayloads()
    {
        using var database = new SqliteTestDatabase();
        var user = new UserLocal
        {
            Name = "Maria Silva",
            Registration = "REG-001",
            Username = "maria",
            NormalizedUsername = "MARIA",
            Email = "maria@example.test",
            NormalizedEmail = "MARIA@EXAMPLE.TEST",
            Phone = "5551999999999",
            PasswordHash = "hash-secret",
            Salt = "salt-secret",
            Role = "Operator",
            CreatedAt = DateTime.UtcNow
        };
        database.Context.Users.Add(user);
        await database.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        database.Context.Sessions.Add(new SessionLocal
        {
            Username = user.Username,
            DeviceAddress = "http://192.168.10.20:8080",
            SessionString = "session-secret",
            CreatedAt = DateTime.UtcNow,
            IsActive = true
        });
        foreach (var otherUsername in new[] { user.Registration, user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) })
        {
            database.Context.Sessions.Add(new SessionLocal
            {
                Username = otherUsername,
                DeviceAddress = "http://localhost",
                SessionString = "another-session",
                CreatedAt = DateTime.UtcNow,
                IsActive = true
            });
        }
        database.Context.Photos.Add(new PhotoLocal { UserId = user.Id, Base64Image = "photo-secret-base64", FileName = "person.jpg", CreatedAt = DateTime.UtcNow });
        database.Context.BiometricTemplates.Add(new BiometricTemplateLocal { UserId = user.Id, Template = "biometric-template-secret", CreatedAt = DateTime.UtcNow });
        database.Context.Cards.Add(new CardLocal { UserId = user.Id, Value = "card-secret", CreatedAt = DateTime.UtcNow });
        database.Context.QRCodes.Add(new QRCodeLocal { UserId = user.Id, Value = "qr-secret", CreatedAt = DateTime.UtcNow });
        database.Context.AccessLogs.Add(new AccessLogLocal { UserId = user.Id, Event = 1, Info = "access-secret", Time = DateTime.UtcNow, CreatedAt = DateTime.UtcNow });
        database.Context.MonitorEvents.Add(new MonitorEventLocal
        {
            EventId = Guid.NewGuid(),
            UserId = user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            RawJson = "{\"payload\":\"monitor-secret\"}",
            Payload = "{\"payload\":\"monitor-secret\"}",
            EventType = "callback:test",
            Status = "received",
            CreatedAt = DateTime.UtcNow,
            ReceivedAt = DateTime.UtcNow
        });
        database.Context.PushCommands.Add(new PushCommandLocal
        {
            CommandId = Guid.NewGuid(),
            UserId = user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            RawJson = "{\"payload\":\"push-secret\"}",
            Payload = "{\"payload\":\"push-secret\"}",
            CommandType = "result",
            Status = "completed",
            CreatedAt = DateTime.UtcNow,
            ReceivedAt = DateTime.UtcNow
        });
        await database.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = new PrivacySubjectReportService(database.Context);
        var report = await service.BuildReportAsync("maria@example.test", TestContext.Current.CancellationToken);
        var serialized = JsonSerializer.Serialize(report);

        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "Usuários locais").RecordCount);
        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "Sessões locais").RecordCount);
        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "Fotos faciais locais").RecordCount);
        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "Templates biométricos locais").RecordCount);
        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "Cartões RFID/tags").RecordCount);
        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "QR Codes").RecordCount);
        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "Logs de acesso locais").RecordCount);
        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "Callbacks e monitoramento").RecordCount);
        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "Push e resultados").RecordCount);

        Assert.DoesNotContain("maria@example.test", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Maria Silva", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hash-secret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("salt-secret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("session-secret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("photo-secret-base64", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("biometric-template-secret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("card-secret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("qr-secret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("monitor-secret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("push-secret", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BuildReportAsync_UsesNumericIdentifierForLocalOperationalTables()
    {
        using var database = new SqliteTestDatabase();
        database.Context.AccessLogs.Add(new AccessLogLocal
        {
            UserId = 42,
            Event = 1,
            Time = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow
        });
        await database.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = new PrivacySubjectReportService(database.Context);
        var report = await service.BuildReportAsync("42", TestContext.Current.CancellationToken);

        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "Logs de acesso locais").RecordCount);
        Assert.Contains(report.MatchedUserRefs, item => item.StartsWith("ref:", StringComparison.Ordinal));
    }
}
