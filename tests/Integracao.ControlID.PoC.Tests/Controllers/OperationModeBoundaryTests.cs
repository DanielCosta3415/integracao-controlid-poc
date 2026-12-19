using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.OperationModes;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.OperationModes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class OperationModeBoundaryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("""{"ids":1}""")]
    [InlineData("""{"ids":[]}""")]
    [InlineData("""{"ids":[1,2]}""")]
    [InlineData("""{"ids":[1],"error":"failed"}""")]
    [InlineData("""{"ids":[true]}""")]
    [InlineData("""{"ids":["9223372036854775808"]}""")]
    [InlineData("""{"ids":[-1]}""")]
    public void Creation_RequiresOneUnambiguousPositiveId(string? json)
    {
        Assert.Null(OperationModeResponseReader.ReadFirstId(json == null ? null : Payload(json)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("""{"devices":{}}""")]
    [InlineData("""{"devices":[null]}""")]
    [InlineData("""{"devices":[{"name":"hub","ip":"app.invalid"}]}""")]
    [InlineData("""{"devices":[{"id":1}]}""")]
    [InlineData("""{"devices":[{"id":1,"name":true}]}""")]
    [InlineData("""{"devices":[{"id":1,"name":"hub"}]}""")]
    [InlineData("""{"devices":[{"id":1,"name":"hub","ip":1}]}""")]
    [InlineData("""{"devices":[{"id":1,"name":"hub","ip":"other.invalid"}]}""")]
    [InlineData("""{"devices":[{"id":1,"name":"hub","ip":"app.invalid","public_key":{}}]}""")]
    public void InvalidLookup_IsNeitherAbsenceNorAReusableServer(string? json)
    {
        var lookup = OperationModeResponseReader.ReadOnlineServer(
            json == null ? null : Payload(json), "hub", "app.invalid", null);

        Assert.False(lookup.Absent);
        Assert.Null(lookup.Candidate);
    }

    [Theory]
    [InlineData("null", "", 17L)]
    [InlineData("null", "fixture", null)]
    [InlineData("\"fixture\"", "fixture", 17L)]
    [InlineData("\"fixture\"", "other", null)]
    [InlineData("null", null, 17L)]
    [InlineData("\"fixture\"", null, null)]
    public void Lookup_RequiresMatchingOptionalPublicKey(string remoteKey, string? requestedKey, long? expected)
    {
        var payload = Payload($$"""
            {"devices":[{"id":"17","name":"hub","ip":"app.invalid","public_key":{{remoteKey}} }]}
            """);

        var lookup = OperationModeResponseReader.ReadOnlineServer(payload, "hub", "app.invalid", requestedKey);

        Assert.False(lookup.Absent);
        Assert.Equal(expected, lookup.Candidate);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"session_is_valid":"unknown"}""")]
    public void Absent_or_unrecognized_session_state_is_not_a_confirmed_expiration(string? json)
    {
        Assert.Null(OperationModeResponseReader.ReadSessionValidity(json is null ? null : Payload(json)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServerTransportFailure_RequiresConfirmationAndNeverRetriesCreation(bool failDuringCreation)
    {
        using var db = new SqliteTestDatabase();
        var lookups = 0;
        var handler = new RecordingHttpMessageHandler
        {
            Respond = request => new Uri(request.Url).AbsolutePath switch
            {
                "/load_objects.fcgi" when !failDuringCreation => throw new HttpRequestException("lookup"),
                "/load_objects.fcgi" when ++lookups == 1 => (HttpStatusCode.OK, """{"devices":[]}"""),
                "/load_objects.fcgi" => (HttpStatusCode.OK, """{"devices":[{"id":17,"name":"hub","ip":"https://app.invalid"}]}"""),
                "/create_objects.fcgi" => throw new HttpRequestException("creation"),
                "/get_configuration.fcgi" => (HttpStatusCode.OK, """{"online_client":{"server_id":99}}"""),
                _ => (HttpStatusCode.OK, "{}")
            }
        };
        var model = new OperationModesViewModel
        {
            ConfirmOnlinePrerequisites = true,
            ServerName = "hub",
            ServerUrl = "https://app.invalid",
            ExistingDeviceId = 88
        };

        await Create(db, handler).ApplyPro(model);

        string[] expected = failDuringCreation
            ? ["/load_objects.fcgi", "/create_objects.fcgi", "/load_objects.fcgi"]
            : ["/load_objects.fcgi"];
        Assert.Equal(expected, handler.Requests.Select(r => new Uri(r.Url).AbsolutePath)
            .Where(path => path is not ("/get_configuration.fcgi" or "/system_information.fcgi" or "/session_is_valid.fcgi")));
        Assert.True(model.ReuseExistingDevice);
        Assert.False(model.ConfirmOnlinePrerequisites);
        Assert.NotNull(model.ReconciliationMessage);
        Assert.Equal(99L, model.CurrentServerId);
        Assert.Equal<long?>(failDuringCreation ? 17L : null, model.ExistingDeviceId);
    }

    [Fact]
    public async Task ValidateSession_ReadFailuresClearPriorValidityAndPreserveLocalProfiles()
    {
        using var db = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler
        {
            Respond = request => new Uri(request.Url).AbsolutePath == "/system_information.fcgi"
                ? (HttpStatusCode.OK, "[]")
                : throw new HttpRequestException("fixture-detail")
        };
        const string configured = "https://callback.invalid/root";
        var model = new OperationModesViewModel { SessionValidated = true, CallbackBaseUrl = configured };

        var result = await Create(db, handler).ValidateSession(model);

        Assert.Equal(configured, model.CallbackBaseUrl);
        Assert.Same(model, Assert.IsType<ViewResult>(result).Model);
        Assert.False(string.IsNullOrWhiteSpace(model.ErrorMessage));
        Assert.DoesNotContain("fixture-detail", model.ErrorMessage);
        Assert.Empty(model.ResultMessage);
        Assert.False(model.SessionValidated);
        Assert.Contains("não pôde ser confirmada", model.SessionStatusSummary);
        Assert.Contains(handler.Requests, request => new Uri(request.Url).AbsolutePath == "/session_is_valid.fcgi");
        Assert.Equal("unknown", model.CurrentModeKey);
        Assert.Null(model.DetectedProductModel);
        Assert.Equal(3, model.Profiles.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    public async Task Missing_configuration_keeps_mode_unknown_without_discarding_session_and_serial(string configuration)
    {
        using var db = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler
        {
            Respond = request => new Uri(request.Url).AbsolutePath switch
            {
                "/get_configuration.fcgi" => (HttpStatusCode.OK, configuration),
                "/session_is_valid.fcgi" => (HttpStatusCode.OK, """{"session_is_valid":1}"""),
                "/system_information.fcgi" => (HttpStatusCode.OK, """{"serial":"synthetic"}"""),
                _ => throw new InvalidOperationException()
            }
        };
        var result = await Create(db, handler).Index();
        var model = Assert.IsType<OperationModesViewModel>(Assert.IsType<ViewResult>(result).Model);
        Assert.True(model.SessionValidated);
        Assert.Equal("synthetic", model.DetectedSerialNumber);
        Assert.Equal("unknown", model.CurrentModeKey);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData("0", "standalone", "warning")]
    [InlineData("true", "enterprise", "danger")]
    [InlineData("invalid", "unknown", "neutral")]
    public async Task Index_HandlesInvalidNumericSettingsIndependentlyOfModeAndSession(
        string online, string mode, string tone)
    {
        using var db = new SqliteTestDatabase();
        var config = JsonSerializer.Serialize(new
        {
            general = new { online, local_identification = false },
            online_client = new { max_request_attempts = "invalid", server_id = "invalid" }
        });
        var handler = new RecordingHttpMessageHandler
        {
            Respond = request => new Uri(request.Url).AbsolutePath switch
            {
                "/get_configuration.fcgi" => (HttpStatusCode.OK, config),
                "/session_is_valid.fcgi" => (HttpStatusCode.OK, """{"session_is_valid":0}"""),
                _ => (HttpStatusCode.OK, """{"product_name":"Fixture","serial":"synthetic"}""")
            }
        };

        var result = await Create(db, handler).Index();

        var model = Assert.IsType<OperationModesViewModel>(Assert.IsType<ViewResult>(result).Model);
        Assert.Equal(mode, model.CurrentModeKey);
        Assert.Equal(tone, model.CurrentModeTone);
        Assert.Equal(new OperationModesViewModel().MaxRequestAttempts, model.MaxRequestAttempts);
        Assert.Null(model.CurrentServerId);
        Assert.False(model.SessionValidated);
        Assert.Contains("Refaça o login", model.SessionStatusSummary);
        Assert.Equal("synthetic", model.DetectedSerialNumber);
    }

    private static OfficialApiJsonPayload Payload(string json) => new(JsonSerializer.Deserialize<JsonElement>(json));

    private static OperationModesController Create(SqliteTestDatabase db, RecordingHttpMessageHandler handler)
    {
        const string address = "http://device.local";
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Features.Set<ISessionFeature>(new TestSessionFeature());
        context.Session.SetString("ControlID_DeviceAddress", address);
        var api = OfficialApiTestFactory.Create(context, handler);
        api.SetDeviceSession(address, Guid.NewGuid().ToString("N"));
        return new OperationModesController(api, new(), new(), new(),
            new MonitorEventRepository(db.Context, NullLogger<MonitorEventRepository>.Instance),
            NullLogger<OperationModesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }
}
