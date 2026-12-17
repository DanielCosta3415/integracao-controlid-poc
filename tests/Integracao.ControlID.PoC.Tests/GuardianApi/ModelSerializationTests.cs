using System.Text.Json;
using System.Text.Json.Nodes;
using Integracao.ControlID.PoC.Models.ControlIDApi;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public sealed class ModelSerializationTests
{
    // These fixtures exercise the local CLR models, not a firmware's wire format.
    private static T RoundTrip<T>(string json) where T : class
    {
        var model = JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web);
        Assert.NotNull(model);
        var serialized = JsonSerializer.SerializeToNode(model, JsonSerializerOptions.Web);
        Assert.NotNull(serialized);
        foreach (var field in JsonNode.Parse(json)!.AsObject())
        {
            Assert.True(serialized.AsObject().ContainsKey(field.Key), field.Key);
            Assert.True(JsonNode.DeepEquals(field.Value, serialized[field.Key]), field.Key);
        }
        return model;
    }

    [Fact]
    public void AccessLog_ConvertsUtcSecondsIndependentlyOfRawDeviceTimestamp()
    {
        var missing = RoundTrip<AccessLog>("""{"id":1,"time":null,"unixTime":77,"userId":null}""");
        Assert.Null(missing.TimeAsUnix);
        var log = RoundTrip<AccessLog>("""{"id":2,"time":"1969-12-31T23:59:59Z","unixTime":77,"event":4,"deviceId":9007199254740993,"portalId":0,"info":"fixture"}""");
        Assert.Equal(-1L, log.TimeAsUnix);
        Assert.Equal(77L, log.UnixTime);
        Assert.Equal(9007199254740993L, log.DeviceId);
    }

    [Fact]
    public void Credentials_PreserveLeadingZerosBinaryEncodingAndOpenValidityIntervals()
    {
        var card = RoundTrip<Card>("""{"id":12,"userId":33,"value":"000123","type":"fixture","beginTime":0,"endTime":null,"status":"active"}""");
        var code = RoundTrip<QRCode>("""{"id":13,"userId":33,"value":"000123","beginTime":0,"endTime":null,"status":"active","notes":"fixture"}""");
        var template = RoundTrip<BiometricTemplate>("""{"id":14,"userId":33,"template":"AAEC","type":1,"fingerPosition":0,"fingerType":null,"beginTime":0,"endTime":null}""");
        Assert.Equal(card.UserId, template.UserId);
        Assert.Equal(card.Value, code.Value);
        Assert.DoesNotContain(code.Value, code.ToString());
        var fields = JsonSerializer.SerializeToElement(code, JsonSerializerOptions.Web);
        Assert.Equal(new[] { "beginTime", "createdAt", "endTime", "id", "notes", "status", "updatedAt", "userId", "value" },
            fields.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal(new byte[] { 0, 1, 2 }, Convert.FromBase64String(template.Template));
        Assert.Contains("Id=13", code.ToString());
    }

    [Fact]
    public void Media_SeparatesImageBytesFromDiagnosticSummary()
    {
        var photo = RoundTrip<Photo>("""{"id":7,"userId":9,"base64Image":"AAECAw==","fileName":"fixture.png","format":"png","status":"new","description":"synthetic","fileSize":4,"timestamp":null}""");
        var logo = RoundTrip<Logo>("""{"id":8,"base64Image":"AAECAw==","fileName":"logo.png","format":"png","description":"synthetic","fileSize":4,"timestamp":null}""");
        Assert.Equal(photo.FileSize, Convert.FromBase64String(photo.Base64Image).LongLength);
        var fields = JsonSerializer.SerializeToElement(photo, JsonSerializerOptions.Web);
        Assert.Equal(new[] { "base64Image", "createdAt", "description", "fileName", "fileSize", "format", "id", "status", "timestamp", "updatedAt", "userId" },
            fields.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal(logo.FileSize, Convert.FromBase64String(logo.Base64Image).LongLength);
        Assert.DoesNotContain(photo.Base64Image, photo.ToString());
        Assert.DoesNotContain(logo.Base64Image, logo.ToString());
    }

    [Fact]
    public void Gpio_DistinguishesInputFromOutputAndMissingObservationTime()
    {
        var empty = new GpioState();
        Assert.Empty(empty.Inputs);
        Assert.Empty(empty.Outputs);
        Assert.Contains("RetrievedAt: null", empty.ToString());
        var state = RoundTrip<GpioState>("""{"inputs":{"A":false},"outputs":{"A":true},"retrievedAt":"2025-01-02T03:04:05Z","info":"fixture"}""");
        Assert.False(state.Inputs["A"]);
        Assert.True(state.Outputs["A"]);
        Assert.Contains("2025-01-02T03:04:05", state.ToString());
    }

    [Fact]
    public void Hardware_PreservesUnknownSensorStateAndTextualUptime()
    {
        var status = RoundTrip<HardwareStatus>("""{"status":"online","firmware":"fixture","temperature":-2,"doorOpen":false,"tamper":null,"powerVoltage":12.5,"sensorsInfo":"fixture","retrievedAt":null}""");
        var info = RoundTrip<SystemInfo>("""{"serial":"00007","version":"1","model":"simulated","hostname":"fixture.invalid","firmware":"fixture","uptime":"001:02:03","retrievedAt":null,"additionalInfo":null}""");
        Assert.Null(status.Tamper);
        Assert.False(status.DoorOpen);
        Assert.Equal(info.Firmware, status.Firmware);
        Assert.Contains("Status=online", status.ToString());
    }

    [Fact]
    public void PushAndAction_PreserveNestedJsonAsTextAndSeparateDeliveryFromExecution()
    {
        var push = RoundTrip<PushCommand>("""{"commandId":"00000000-0000-0000-0000-000000000017","receivedAt":"2025-01-02T03:04:05Z","commandType":"fixture","rawJson":"raw-fixture","status":"delivery_uncertain","payload":"{\"attempt\":2}","deviceId":"001","userId":"002","sourceIp":"192.0.2.1","errorCode":"timeout"}""");
        var action = RoundTrip<RemoteAction>("""{"id":17,"action":"fixture","parameters":"{\"attempt\":2}","result":"","statusCode":null,"executedAt":null,"performedBy":"synthetic","notes":"pending"}""");
        Assert.Equal(push.Payload, action.Parameters);
        Assert.Null(action.StatusCode);
        Assert.Contains(push.CommandId.ToString(), push.ToString());
        Assert.DoesNotContain(push.RawJson, push.ToString());
        Assert.DoesNotContain(action.Parameters, action.ToString());
    }

    [Fact]
    public void Error_KeepsCorrelationAndStatusDistinctFromAdditionalData()
    {
        var error = RoundTrip<ErrorInfo>("""{"errorId":"00000000-0000-0000-0000-000000000017","message":"fixture","stackTrace":"","occurredAt":"2025-01-02T03:04:05Z","path":"/fixture","statusCode":503,"innerException":"","user":"","additionalData":"synthetic-context"}""");
        Assert.Contains(error.ErrorId.ToString(), error.ToString());
        Assert.Contains("Status=503", error.ToString());
        Assert.DoesNotContain(error.AdditionalData, error.ToString());
    }

    [Fact]
    public void DiagnosticSummaries_OmitCredentialsPersonalFieldsAndRawContent()
    {
        const string marker = "private-fixture";
        const int owner = 753186;
        object[] records =
        [
            new QRCode { UserId = owner, Value = marker, Notes = marker, Status = marker },
            new ErrorInfo { User = marker, Path = marker, StackTrace = marker, Message = marker, InnerException = marker },
            new Photo { UserId = owner, Base64Image = marker, FileName = marker, Description = marker, Format = marker },
            new Logo { Base64Image = marker, FileName = marker, Description = marker, Format = marker },
            new RemoteAction { PerformedBy = marker, Parameters = marker, Result = marker, Notes = marker, Action = marker },
            new PushCommand { DeviceId = marker, UserId = marker, SourceIp = marker, RawJson = marker, Payload = marker, Status = marker, CommandType = marker },
            new MonitorEvent { DeviceId = marker, UserId = marker, SourceIp = marker, RawJson = marker, Payload = marker, Notes = marker, EventType = marker }
        ];
        foreach (var record in records)
        {
            var summary = record.ToString();
            Assert.DoesNotContain(marker, summary);
            Assert.DoesNotContain("753186", summary);
        }
    }

    [Fact]
    public void AuditAndRules_PreserveOptionalReferencesAndEffectiveDates()
    {
        var change = RoundTrip<ChangeLog>("""{"id":8,"operationType":"update","tableName":"rules","tableId":11,"timestamp":"2025-01-02T03:04:05Z","performedBy":"fixture","description":"revision"}""");
        var rule = RoundTrip<AccessRule>("""{"id":11,"name":"fixture","type":2,"priority":0,"beginTime":"2025-01-02T03:04:05Z","endTime":null,"status":"active"}""");
        var config = RoundTrip<ConfigGroup>("""{"id":12,"group":"fixture","key":"enabled","value":"0","description":"synthetic","modifiedBy":"fixture","status":"active"}""");
        var turn = RoundTrip<CatraEvent>("""{"id":13,"direction":0,"time":null,"info":"fixture","userId":null,"deviceId":2}""");
        Assert.Equal(change.TableId, rule.Id);
        Assert.Equal(change.Timestamp, rule.BeginTime);
        Assert.Equal("0", config.Value);
        Assert.Null(turn.UserId);
    }
}
