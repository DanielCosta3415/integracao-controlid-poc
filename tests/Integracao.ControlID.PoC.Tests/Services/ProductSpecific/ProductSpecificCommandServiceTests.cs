using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.Services.ProductSpecific;
using Integracao.ControlID.PoC.Tests.GuardianApi;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.ProductSpecific;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.ProductSpecific;

public class ProductSpecificCommandServiceTests
{
    private readonly DeviceScenario _device = new();
    private readonly ProductSpecificViewModel _model = new();
    private readonly ProductSpecificCommandService _service;

    public ProductSpecificCommandServiceTests()
    {
        var reader = new ProductSpecificJsonReader();
        _service = new ProductSpecificCommandService(
            _device.Api,
            new ProductSpecificConfigurationPayloadFactory(),
            new ProductSpecificSnapshotService(_device.Api, reader),
            reader,
            new OfficialApiResultPresentationService(),
            new UploadedFileBase64Encoder(),
            NullLogger<ProductSpecificCommandService>.Instance);
    }

    [Theory]
    [InlineData(true, "/upgrade_ten_thousand_face_templates.fcgi")]
    [InlineData(false, "/idflex_upgrade_enterprise.fcgi")]
    public async Task Upgrade_SendsOnlyTheSelectedProductLicense(bool face, string path)
    {
        _model.IdFaceProPassword = Guid.NewGuid().ToString("N");
        _model.IdFlexEnterprisePassword = Guid.NewGuid().ToString("N");
        var license = face ? _model.IdFaceProPassword : _model.IdFlexEnterprisePassword;
        _device.Handler.EnqueueJson("""{"accepted":true}""");

        if (face)
            await _service.UpgradeIdFaceAsync(_model);
        else
            await _service.UpgradeEnterpriseAsync(_model);

        AssertSuccess("upgrades");
        var request = AssertPosts(path);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Single(body.RootElement.EnumerateObject());
        Assert.Equal(license, body.RootElement.GetProperty("password").GetString());
        Assert.DoesNotContain(license, request.Url);
        Assert.Equal("""{"accepted":true}""", _model.ResponseJson);
    }

    [Fact]
    public async Task RefreshLeds_RejectionDoesNotPresentDeviceBodyAsSuccess()
    {
        _device.Handler.EnqueueJson("""{"detail":"fixture-internal"}""", HttpStatusCode.BadRequest);

        await _service.RefreshLedsAsync(_model);

        AssertPosts("/reread_leds_settings.fcgi");
        AssertFailure("signals", "LEDs");
        Assert.DoesNotContain("fixture-internal", _model.ErrorMessage);
    }

    [Theory]
    [InlineData("facial", "led_white", "brightness", "47")]
    [InlineData("qr", "barras", "totp_window_size", "45")]
    [InlineData("power", "general", "energy_mode", "2")]
    [InlineData("streaming", "onvif", "rtsp_port", "8554")]
    [InlineData("access-audio", "buzzer", "audio_message_volume_gain", "3")]
    [InlineData("signals", "general", "relay1_timeout", "1700")]
    public async Task ApplySettings_WritesSelectedModuleOnce(string section, string module, string key, string expected)
    {
        _model.FaceLedBrightness = 47;
        _model.QrModule = "barras";
        _model.QrTotpWindowSize = 45;
        _model.EnergyMode = "2";
        _model.StreamingRtspPort = 8554;
        _model.AccessAudioVolumeGain = "3";
        _model.SignalRelayTimeout = 1700;
        _device.Handler.EnqueueJson("""{"saved":true}""");

        await (section switch
        {
            "facial" => _service.ApplyFacialSettingsAsync(_model),
            "qr" => _service.ApplyQrCodeSettingsAsync(_model),
            "power" => _service.ApplyPowerSettingsAsync(_model),
            "streaming" => _service.ApplyStreamingSettingsAsync(_model),
            "access-audio" => _service.ApplyAccessAudioSettingsAsync(_model),
            "signals" => _service.ApplySignalsAsync(_model),
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        });

        AssertSuccess(section);
        using var body = JsonDocument.Parse(AssertPosts("/set_configuration.fcgi").Body);
        string[] modules = section == "facial"
            ? ["camera_overlay", "face_id", "face_module", "general", "identifier", "led_white"]
            : [module];
        Assert.Equal(modules, body.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(expected, body.RootElement.GetProperty(module).GetProperty(key).GetString());
        using var response = JsonDocument.Parse(_model.ResponseJson);
        Assert.True(response.RootElement.GetProperty("saved").GetBoolean());
    }

    [Fact]
    public async Task ApplySipSettings_ReportsOriginalResponseAndReadsBackEffectiveSettings()
    {
        _model.SipServerPort = 5070;
        _device.Handler.EnqueueJson("""{"saved":true}""");
        _device.Handler.EnqueueJson("""{"pjsip":{"server_port":"5071"}}""");
        _device.Handler.EnqueueJson("""{"status":2,"in_call":1}""");

        await _service.ApplySipSettingsAsync(_model);

        AssertSuccess("sip");
        var request = AssertPosts("/set_configuration.fcgi", "/get_configuration.fcgi", "/get_sip_status.fcgi");
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal("5070", body.RootElement.GetProperty("pjsip").GetProperty("server_port").GetString());
        Assert.Equal(5071, _model.SipServerPort);
        Assert.Equal(2, _model.SipStatusCode);
        Assert.True(_model.SipInCall);
        using var response = JsonDocument.Parse(_model.ResponseJson);
        Assert.True(response.RootElement.GetProperty("saved").GetBoolean());
    }

    [Theory]
    [InlineData(true, "/make_sip_call.fcgi")]
    [InlineData(false, "/finalize_sip_call.fcgi")]
    public async Task SipCall_RefreshesCallStateAfterCommand(bool start, string path)
    {
        _model.SipCallTarget = "0042";
        _model.SipInCall = !start;
        _device.Handler.EnqueueJson("{}");
        _device.Handler.EnqueueJson("""{"pjsip":{"branch":"701"}}""");
        _device.Handler.EnqueueJson(start ? """{"status":1,"in_call":true}""" : """{"status":1,"in_call":false}""");

        if (start)
            await _service.MakeSipCallAsync(_model);
        else
            await _service.FinalizeSipCallAsync(_model);

        AssertSuccess("sip");
        var request = AssertPosts(path, "/get_configuration.fcgi", "/get_sip_status.fcgi");
        if (start)
        {
            using var body = JsonDocument.Parse(request.Body);
            Assert.Equal("0042", body.RootElement.GetProperty("target").GetString());
        }
        Assert.Equal("701", _model.SipBranch);
        Assert.Equal(start, _model.SipInCall);
    }

    [Fact]
    public async Task MakeSipCall_RejectionSkipsSnapshotAndPreservesStatus()
    {
        _model.SipStatusCode = 2;
        _device.Handler.EnqueueJson("""{"status":0}""", HttpStatusCode.BadRequest);

        await _service.MakeSipCallAsync(_model);

        AssertPosts("/make_sip_call.fcgi");
        AssertFailure("sip", "iniciar chamada SIP");
        Assert.Equal(2, _model.SipStatusCode);
    }

    [Fact]
    public async Task RefreshSipStatus_AcceptsNumericStrings()
    {
        _device.Handler.EnqueueJson("""{"status":"2","in_call":"1"}""");

        await _service.RefreshSipStatusAsync(_model);

        AssertPosts("/get_sip_status.fcgi");
        AssertSuccess("sip");
        Assert.Equal(2, _model.SipStatusCode);
        Assert.True(_model.SipInCall);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"in_call":false}""")]
    [InlineData("""{"status":"unknown","in_call":false}""")]
    public async Task RefreshSipStatus_InvalidStatusDoesNotPartiallyUpdateCall(string json)
    {
        _model.SipStatusCode = 3;
        _model.SipInCall = true;
        _device.Handler.EnqueueJson(json);

        await _service.RefreshSipStatusAsync(_model);

        AssertPosts("/get_sip_status.fcgi");
        AssertFailure("sip", "status SIP reconhecido");
        Assert.Equal(3, _model.SipStatusCode);
        Assert.True(_model.SipInCall);
    }

    [Theory]
    [InlineData("""{"file_exists":true}""", true, "possui")]
    [InlineData("""{"file_exists":"0"}""", false, "Não há")]
    public async Task CheckSipAudio_DistinguishesPresenceFromAbsence(string json, bool expected, string message)
    {
        _model.SipAudioExists = !expected;
        _device.Handler.EnqueueJson(json);

        await _service.CheckSipAudioAsync(_model);

        AssertPosts("/has_pjsip_audio_message.fcgi");
        AssertSuccess("sip-audio");
        Assert.Equal(expected, _model.SipAudioExists);
        Assert.Contains(message, _model.ResultMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"file_exists":2}""")]
    public async Task CheckSipAudio_UnknownPresenceIsNotAbsence(string json)
    {
        _model.SipAudioExists = true;
        _device.Handler.EnqueueJson(json);

        await _service.CheckSipAudioAsync(_model);

        AssertPosts("/has_pjsip_audio_message.fcgi");
        AssertFailure("sip-audio", "toque SIP cadastrado");
        Assert.True(_model.SipAudioExists);
    }

    [Fact]
    public async Task CheckAccessAudio_UpdatesEventFlagsIndependently()
    {
        _model.AccessAudioHasAuthorized = true;
        _model.AccessAudioHasUseMask = true;
        _device.Handler.EnqueueJson("""{"not_identified":1,"authorized":false,"not_authorized":"1","use_mask":0}""");

        await _service.CheckAccessAudioAsync(_model);

        AssertPosts("/has_audio_access_messages.fcgi");
        AssertSuccess("access-audio");
        Assert.True(_model.AccessAudioHasNotIdentified);
        Assert.False(_model.AccessAudioHasAuthorized);
        Assert.True(_model.AccessAudioHasNotAuthorized);
        Assert.False(_model.AccessAudioHasUseMask);
    }

    [Theory]
    [InlineData(true, "sip-audio")]
    [InlineData(false, "access-audio")]
    public async Task UploadAudio_InvalidSignatureStopsBeforeDevice(bool sip, string section)
    {
        using var stream = new MemoryStream("RIFF0000FAKE"u8.ToArray());
        var file = new FormFile(stream, 0, stream.Length, "audio", "sound.wav") { Headers = new HeaderDictionary(), ContentType = "audio/wav" };
        if (sip)
        {
            _model.SipAudioFile = file;
            await _service.UploadSipAudioAsync(_model);
        }
        else
        {
            _model.AccessAudioFile = file;
            await _service.UploadAccessAudioAsync(_model);
        }

        Assert.Empty(_device.Handler.Requests);
        AssertFailure(section, "WAV valido");
    }

    [Theory]
    [InlineData(true, "sip-audio")]
    [InlineData(false, "access-audio")]
    public async Task UploadAudio_SendsBinaryBlockAndRefreshesMatchingPresence(bool sip, string section)
    {
        using var stream = new MemoryStream(WavBytes());
        var file = new FormFile(stream, 0, stream.Length, "audio", "sound.wav") { Headers = new HeaderDictionary(), ContentType = "audio/wav" };
        _device.Handler.EnqueueJson("""{"received":true}""");
        RecordedHttpRequest request;
        if (sip)
        {
            _model.SipAudioFile = file;
            _model.SipAudioCurrent = 2;
            _model.SipAudioTotal = 3;
            _device.Handler.EnqueueJson("""{"file_exists":true}""");

            await _service.UploadSipAudioAsync(_model);

            request = AssertPosts("/set_pjsip_audio_message.fcgi", "/has_pjsip_audio_message.fcgi");
            Assert.True(_model.SipAudioExists);
        }
        else
        {
            _model.AccessAudioFile = file;
            _model.AccessAudioEvent = "not_authorized";
            _model.AccessAudioCurrent = 2;
            _model.AccessAudioTotal = 3;
            _device.Handler.EnqueueJson("""{"buzzer":{"audio_message_volume_gain":"4"}}""");
            _device.Handler.EnqueueJson("""{"not_authorized":true}""");

            await _service.UploadAccessAudioAsync(_model);

            request = AssertPosts("/set_audio_access_message.fcgi", "/get_configuration.fcgi", "/has_audio_access_messages.fcgi");
            Assert.True(_model.AccessAudioHasNotAuthorized);
            Assert.Equal("4", _model.AccessAudioVolumeGain);
        }

        AssertSuccess(section);
        Assert.Equal("application/octet-stream", request.ContentType);
        Assert.Equal(WavBytes(), request.BodyBytes);
        var query = QueryHelpers.ParseQuery(new Uri(request.Url).Query);
        Assert.Equal("2", query["current"].ToString());
        Assert.Equal("3", query["total"].ToString());
        if (sip)
            Assert.False(query.ContainsKey("event"));
        else
            Assert.Equal("not_authorized", query["event"].ToString());
    }

    [Theory]
    [InlineData(true, "/get_pjsip_audio_message.fcgi", "sip-audio", "sip-ring.wav")]
    [InlineData(false, "/get_audio_access_message.fcgi", "access-audio", "access-use_mask.wav")]
    public async Task DownloadAudio_ReturnsEventSpecificWav(bool sip, string path, string section, string name)
    {
        _model.AccessAudioEvent = "use_mask";
        var content = new ByteArrayContent(WavBytes());
        content.Headers.ContentType = new("audio/wav");
        _device.Handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

        var download = sip ? await _service.DownloadSipAudioAsync(_model) : await _service.DownloadAccessAudioAsync(_model);

        var request = AssertPosts(path);
        if (!sip)
        {
            using var body = JsonDocument.Parse(request.Body);
            Assert.Equal("use_mask", body.RootElement.GetProperty("event").GetString());
        }
        Assert.Empty(_model.ErrorMessage);
        Assert.Equal(section, _model.ActiveSection);
        Assert.NotNull(download);
        Assert.Equal(name, download.FileName);
        Assert.Equal("audio/wav", download.ContentType);
        Assert.Equal(WavBytes(), download.Result.ResponseBytes);
    }

    [Theory]
    [InlineData(true, "sip-audio")]
    [InlineData(false, "access-audio")]
    public async Task DownloadAudio_DeviceFailureNeverReturnsAFile(bool sip, string section)
    {
        _device.Handler.EnqueueJson("{}", HttpStatusCode.NotFound);

        var download = sip ? await _service.DownloadSipAudioAsync(_model) : await _service.DownloadAccessAudioAsync(_model);

        Assert.Null(download);
        AssertFailure(section, "baixar");
        Assert.Single(_device.Handler.Requests);
    }

    private RecordedHttpRequest AssertPosts(params string[] paths)
    {
        var requests = _device.Handler.Requests;
        Assert.Equal(paths, requests.Select(request => new Uri(request.Url).AbsolutePath));
        Assert.All(requests, request => Assert.Equal("POST", request.Method));
        return requests[0];
    }

    private void AssertSuccess(string section)
    {
        Assert.Empty(_model.ErrorMessage);
        Assert.Equal(section, _model.ActiveSection);
        Assert.Equal("success", _model.ResultStatusType);
        Assert.NotEmpty(_model.ResultMessage);
    }

    private void AssertFailure(string section, string detail)
    {
        Assert.Equal(section, _model.ActiveSection);
        Assert.Contains(detail, _model.ErrorMessage);
        Assert.Empty(_model.ResultStatusType);
        Assert.Empty(_model.ResultMessage);
        Assert.Empty(_model.ResponseJson);
    }

    // PCM mono, 8 kHz, one silent 16-bit sample.
    private static byte[] WavBytes() =>
        Convert.FromHexString("524946462600000057415645666D74201000000001000100401F0000803E00000200100064617461020000000000");
}
