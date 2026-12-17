using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Services.ProductSpecific;
using Integracao.ControlID.PoC.ViewModels.ProductSpecific;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class ProductSnapshotTests
{
    [Fact]
    public async Task Rejected_combined_query_recovers_each_section_without_overwriting_unavailable_status()
    {
        var scenario = new DeviceScenario();
        var rejected = 0;
        scenario.Handler.Respond = request =>
        {
            if (new Uri(request.Url).AbsolutePath != "/get_configuration.fcgi")
                return (HttpStatusCode.NoContent, "");

            var query = JsonSerializer.Deserialize<JsonElement>(request.Body);
            if (query.TryGetProperty("identifier", out _) && query.TryGetProperty("onvif", out _))
            {
                Interlocked.Increment(ref rejected);
                return (HttpStatusCode.BadRequest, """{"error":"unsupported combination"}""");
            }

            return (HttpStatusCode.OK, SectionResponse(query));
        };
        var model = new ProductSpecificViewModel
        {
            QrModule = "barras",
            SipStatusCode = 2,
            SipInCall = true,
            SipAudioExists = true,
            AccessAudioHasAuthorized = true
        };

        await new ProductSpecificSnapshotService(scenario.Api, new()).PopulateAllAsync(model);

        Assert.Equal(1, rejected);
        Assert.Equal(11, scenario.Handler.Requests.Count);
        Assert.All(scenario.Handler.Requests, request => Assert.Equal("POST", request.Method));
        var paths = scenario.Handler.Requests.Select(r => new Uri(r.Url).AbsolutePath).ToArray();
        Assert.Equal("/get_configuration.fcgi", paths[0]);
        Assert.Contains("/get_sip_status.fcgi", paths);
        Assert.Contains("/has_pjsip_audio_message.fcgi", paths);
        Assert.Contains("/has_audio_access_messages.fcgi", paths);
        Assert.False(model.FaceScreenAlwaysOn);
        Assert.True(model.IdentifierPinEnabled);
        Assert.Equal("face_id", model.QrModule);
        Assert.Equal(60, model.QrTotpWindowSize);
        Assert.False(model.QrTotpSingleUse);
        Assert.Equal("2", model.EnergyMode);
        Assert.True(model.StreamingRtspEnabled);
        Assert.False(model.StreamingRtspRgb);
        Assert.False(model.SignalRelayAutoClose);
        Assert.Equal(1750, model.SignalRelayTimeout);
        Assert.True(model.SipEnabled);
        Assert.Equal(5072, model.SipServerPort);
        Assert.Equal("custom", model.AccessAudioAuthorized);
        Assert.Equal(2, model.SipStatusCode);
        Assert.True(model.SipInCall);
        Assert.True(model.SipAudioExists);
        Assert.True(model.AccessAudioHasAuthorized);
    }

    [Fact]
    public async Task Missing_configuration_preserves_previous_settings_but_refreshes_status()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = request => new Uri(request.Url).AbsolutePath switch
        {
            "/get_configuration.fcgi" => (HttpStatusCode.BadRequest, """{"error":"unsupported module"}"""),
            "/get_sip_status.fcgi" => (HttpStatusCode.OK, """{"status":"2","in_call":"1"}"""),
            "/has_pjsip_audio_message.fcgi" => (HttpStatusCode.OK, """{"file_exists":0}"""),
            "/has_audio_access_messages.fcgi" => (HttpStatusCode.OK, """{"authorized":false,"use_mask":"true"}"""),
            _ => throw new InvalidOperationException()
        };
        var model = new ProductSpecificViewModel
        {
            FaceScreenAlwaysOn = false,
            QrModule = "barras",
            QrTotpEnabled = true,
            EnergyMode = "2",
            StreamingRtspEnabled = true,
            SignalRelayEnabled = false,
            SipEnabled = true,
            SipAudioExists = true,
            AccessAudioAuthorized = "custom",
            AccessAudioHasAuthorized = true
        };

        await new ProductSpecificSnapshotService(scenario.Api, new()).PopulateAllAsync(model);

        var reads = scenario.Handler.Requests.Where(r => new Uri(r.Url).AbsolutePath == "/get_configuration.fcgi");
        Assert.Equal(8, reads.Count());
        Assert.False(model.FaceScreenAlwaysOn);
        Assert.Equal("barras", model.QrModule);
        Assert.True(model.QrTotpEnabled);
        Assert.Equal("2", model.EnergyMode);
        Assert.True(model.StreamingRtspEnabled);
        Assert.False(model.SignalRelayEnabled);
        Assert.True(model.SipEnabled);
        Assert.Equal("custom", model.AccessAudioAuthorized);
        Assert.Equal(2, model.SipStatusCode);
        Assert.True(model.SipInCall);
        Assert.False(model.SipAudioExists);
        Assert.False(model.AccessAudioHasAuthorized);
        Assert.True(model.AccessAudioHasUseMask);
    }

    // Match the requested fields, not the scheduling order of the parallel reads.
    private static string SectionResponse(JsonElement query)
    {
        bool Requests(string section, string field) =>
            query.TryGetProperty(section, out var fields) &&
            fields.EnumerateArray().Any(item => item.GetString() == field);

        if (Requests("general", "screen_always_on") && Requests("identifier", "pin_identification_enabled"))
            return """{"general":{"screen_always_on":"0"},"identifier":{"pin_identification_enabled":1}}""";
        if (Requests("barras", "qrcode_legacy_mode_enabled") && Requests("face_id", "totp_window_size"))
            return """{"barras":{"totp_window_size":"30"},"face_id":{"totp_window_size":"60","totp_single_use":"0"}}""";
        if (Requests("general", "energy_mode"))
            return """{"general":{"energy_mode":"2"}}""";
        if (Requests("onvif", "rtsp_rgb"))
            return """{"onvif":{"rtsp_enabled":true,"rtsp_rgb":"0"}}""";
        if (Requests("general", "relay1_timeout"))
            return """{"general":{"relay1_auto_close":"0","relay1_timeout":"1750"}}""";
        if (Requests("pjsip", "server_port"))
            return """{"pjsip":{"enabled":"1","server_port":"5072"}}""";
        if (Requests("buzzer", "audio_message_authorized"))
            return """{"buzzer":{"audio_message_authorized":"custom"}}""";

        throw new InvalidOperationException("Unexpected configuration query.");
    }
}
