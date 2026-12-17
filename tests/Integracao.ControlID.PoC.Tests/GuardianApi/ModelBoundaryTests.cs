using System.Text.Json;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public sealed class ModelBoundaryTests
{
    private static readonly DateTime Start = new(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void SqlitePreservesIndependentCredentialWindowsAndFingerMetadata()
    {
        using var database = new SqliteTestDatabase();
        var db = database.Context;
        var revised = Start.AddMinutes(5);
        var end = Start.AddHours(8);
        db.AddRange(
            new AccessRuleLocal
            {
                Name = "shift",
                Type = 2,
                BeginTime = Start,
                EndTime = end,
                CreatedAt = Start,
                UpdatedAt = revised
            },
            new CardLocal
            {
                UserId = 71,
                Value = "00071",
                BeginTime = Start,
                EndTime = null,
                CreatedAt = Start,
                UpdatedAt = revised
            },
            new QRCodeLocal
            {
                UserId = 71,
                Value = "synthetic-qr",
                BeginTime = revised,
                EndTime = end,
                CreatedAt = Start,
                UpdatedAt = revised
            },
            new BiometricTemplateLocal
            {
                UserId = 71,
                Template = "synthetic-template",
                FingerPosition = 4,
                FingerType = 1,
                BeginTime = Start,
                EndTime = end.AddDays(1),
                CreatedAt = Start,
                UpdatedAt = revised
            });
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var rule = db.AccessRules.Single();
        Assert.Equal(2, rule.Type);
        Assert.Equal(Start, rule.BeginTime);
        Assert.Equal(end, rule.EndTime);
        Assert.Equal(revised, rule.UpdatedAt);

        var card = db.Cards.Single(c => c.UserId == 71);
        Assert.Equal("00071", card.Value);
        Assert.Equal(Start, card.BeginTime);
        Assert.Null(card.EndTime);
        Assert.Equal(revised, card.UpdatedAt);

        var qr = db.QRCodes.Single(q => q.UserId == 71);
        Assert.Equal("synthetic-qr", qr.Value);
        Assert.Equal(revised, qr.BeginTime);
        Assert.Equal(end, qr.EndTime);
        Assert.Equal(revised, qr.UpdatedAt);

        var template = db.BiometricTemplates.Single(t => t.UserId == 71);
        Assert.Equal("synthetic-template", template.Template);
        Assert.Equal(4, template.FingerPosition);
        Assert.Equal(1, template.FingerType);
        Assert.Equal(Start, template.BeginTime);
        Assert.Equal(end.AddDays(1), template.EndTime);
        Assert.Equal(revised, template.UpdatedAt);
    }

    [Fact]
    public void SqliteKeepsCaptureTimesSeparateFromImageRevisions()
    {
        using var database = new SqliteTestDatabase();
        var db = database.Context;
        db.AddRange(
            new PhotoLocal
            {
                UserId = 72,
                Base64Image = "AQID",
                Timestamp = Start.AddHours(-1),
                CreatedAt = Start,
                UpdatedAt = Start.AddSeconds(1)
            },
            new LogoLocal
            {
                Base64Image = "BAUG",
                Timestamp = Start.AddDays(-1),
                CreatedAt = Start,
                UpdatedAt = Start.AddSeconds(2)
            });
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var photo = db.Photos.Single(p => p.UserId == 72);
        Assert.Equal("AQID", photo.Base64Image);
        Assert.Equal(Start.AddHours(-1), photo.Timestamp);
        Assert.Equal(Start.AddSeconds(1), photo.UpdatedAt);
        var logo = db.Logos.Single();
        Assert.Equal("BAUG", logo.Base64Image);
        Assert.Equal(Start.AddDays(-1), logo.Timestamp);
        Assert.Equal(Start.AddSeconds(2), logo.UpdatedAt);
    }

    [Fact]
    public void SqliteLinksConfigurationAuditToLargeKeyAndPreservesEventChronology()
    {
        using var database = new SqliteTestDatabase();
        var db = database.Context;
        const long key = 4_294_967_297L;
        var recorded = Start.AddSeconds(3);
        var revised = recorded.AddMinutes(1);
        db.AddRange(
            new ConfigLocal
            {
                Id = key,
                Group = "display",
                Key = "contrast",
                Value = "high",
                CreatedAt = Start,
                UpdatedAt = recorded
            },
            new ChangeLogLocal
            {
                TableName = "Configs",
                TableId = key,
                OperationType = "update",
                Timestamp = Start,
                CreatedAt = recorded,
                UpdatedAt = revised
            },
            new LogLocal
            {
                EventCode = "config-update",
                Timestamp = Start,
                CreatedAt = recorded,
                UpdatedAt = revised
            });
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var change = db.ChangeLogs.Single(c => c.TableName == "Configs");
        Assert.Equal(key, change.TableId);
        var config = db.Configs.Single(c => c.Id == change.TableId);
        Assert.Equal("high", config.Value);
        Assert.Equal(recorded, config.UpdatedAt);
        Assert.Equal(recorded, change.CreatedAt);
        Assert.Equal(revised, change.UpdatedAt);
        var log = db.Logs.Single(l => l.EventCode == "config-update");
        Assert.Equal(Start, log.Timestamp);
        Assert.Equal(revised, log.UpdatedAt);
    }

    [Fact]
    public void SqlitePersistsCompletionAcrossReloadWithoutChangingOriginalTimestamps()
    {
        using var database = new SqliteTestDatabase();
        var db = database.Context;
        var eventId = Guid.Parse("00000000-0000-0000-0000-000000000017");
        db.AddRange(
            new SyncLocal { SyncType = "users", StartedAt = Start, CreatedAt = Start.AddSeconds(1) },
            new MonitorEventLocal { EventId = eventId, ReceivedAt = Start, CreatedAt = Start },
            new SessionLocal { DeviceAddress = "stub.invalid", CreatedAt = Start, IsActive = true });
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var sync = db.Syncs.Single();
        Assert.Null(sync.FinishedAt);
        var finished = Start.AddMinutes(2);
        sync.FinishedAt = finished;
        sync.UpdatedAt = finished.AddSeconds(1);
        var notification = db.MonitorEvents.Single(e => e.EventId == eventId);
        notification.Status = "processed";
        notification.UpdatedAt = finished;
        var session = db.Sessions.Single();
        session.IsActive = false;
        session.UpdatedAt = finished.AddSeconds(2);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var completed = db.Syncs.Single();
        Assert.Equal(Start, completed.StartedAt);
        Assert.Equal(Start.AddSeconds(1), completed.CreatedAt);
        Assert.Equal(finished, completed.FinishedAt);
        Assert.Equal(finished.AddSeconds(1), completed.UpdatedAt);
        var processed = db.MonitorEvents.Single(e => e.Status == "processed");
        Assert.Equal(eventId, processed.EventId);
        Assert.Equal(Start, processed.ReceivedAt);
        Assert.Equal(finished, processed.UpdatedAt);
        Assert.Equal(finished.AddSeconds(2), db.Sessions.Single(s => !s.IsActive).UpdatedAt);
    }

    [Fact]
    public void WebJsonRetainsRemoteFailureDetailsAndTypedNestedFields()
    {
        const string json = """
            {
              "success": false, "message": "denied", "code": 403,
              "data": {
                "device": { "port": 8443 },
                "user": { "userTypeId": 3, "phone": "000-0000" }
              }
            }
            """;
        var options = JsonSerializerOptions.Web;
        var result = JsonSerializer.Deserialize<RemoteActionResult>(json, options);
        Assert.NotNull(result);
        Assert.False(result.Success);
        Assert.Equal("denied", result.Message);
        Assert.Equal(403, result.Code);
        var data = Assert.IsType<JsonElement>(result.Data);
        var device = data.GetProperty("device").Deserialize<Device>(options);
        var user = data.GetProperty("user").Deserialize<User>(options);
        Assert.NotNull(device);
        Assert.NotNull(user);
        Assert.Equal(8443, device.Port);
        Assert.Equal(3, user.UserTypeId);
        Assert.Equal("000-0000", user.Phone);
        Assert.Null(user.EndTime);
    }

    [Fact]
    public void GroupSummaryOmitsDescriptionAndHandlesMissingDates()
    {
        var group = new Group { Id = 17, Name = "Shift A", Status = "active", Description = "internal note" };

        Assert.Equal("Id=17, Name=Shift A, Status=active, CreatedAt=, UpdatedAt=", group.ToString());
    }

    [Fact]
    public async Task PartialDownloadKeepsUpstreamStatusDistinctFromFileLength()
    {
        var metadata = new OfficialApiStreamMetadata(206, "image/png; version=1", 4096);
        var response = new DefaultHttpContext().Response;
        response.StatusCode = metadata.StatusCode;
        await OfficialApiDownloadResponse.ApplyAsync(response, metadata, "sample.png", "application/octet-stream");

        Assert.Equal(206, response.StatusCode);
        Assert.Equal(4096L, response.ContentLength);
        Assert.Equal("image/png", response.ContentType);
    }
}
