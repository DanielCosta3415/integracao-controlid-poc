using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.ProductSpecific;
using Integracao.ControlID.PoC.Tests.GuardianApi;
using Integracao.ControlID.PoC.ViewModels.AdvancedOfficial;
using Integracao.ControlID.PoC.ViewModels.Devices;
using Integracao.ControlID.PoC.ViewModels.ProductSpecific;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class OfficialFailureBoundaryTests
{
    private readonly DeviceScenario _scenario = new();

    private ProductSpecificController Product()
    {
        var reader = new ProductSpecificJsonReader();
        var snapshot = new ProductSpecificSnapshotService(_scenario.Api, reader);
        var commands = new ProductSpecificCommandService(_scenario.Api, new(), snapshot, reader, new(), new(),
            NullLogger<ProductSpecificCommandService>.Instance);
        return _scenario.Attach(new ProductSpecificController(_scenario.Api, snapshot, commands, new()));
    }

    private AdvancedOfficialController Advanced() =>
        _scenario.Attach(new AdvancedOfficialController(_scenario.Api, new(), NullLogger<AdvancedOfficialController>.Instance));

    private DevicesController Devices() =>
        _scenario.Attach(new DevicesController(_scenario.Api, NullLogger<DevicesController>.Instance));

    [Theory]
    [InlineData(true, "/get_pjsip_audio_message.fcgi", "sip-ring.wav")]
    [InlineData(false, "/get_audio_access_message.fcgi", "access-not_authorized.wav")]
    public async Task AudioDownloadPreservesBinaryAndSelectsRequestedEvent(bool sip, string path, string name)
    {
        byte[] bytes = [82, 73, 70, 70, 0, 255, 128];
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new("audio/wav");
        _scenario.Handler.EnqueueResponse(response);
        var model = new ProductSpecificViewModel { AccessAudioEvent = "not_authorized" };
        var controller = Product();

        var result = sip ? await controller.DownloadSipAudio(model) : await controller.DownloadAccessAudio(model);

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal(bytes, file.FileContents);
        Assert.Equal("audio/wav", file.ContentType);
        Assert.Equal(name, file.FileDownloadName);
        var request = Assert.Single(_scenario.Handler.Requests);
        Assert.Equal(path, new Uri(request.Url).AbsolutePath);
        if (!sip)
            Assert.Equal(model.AccessAudioEvent, JsonSerializer.Deserialize<JsonElement>(request.Body).GetProperty("event").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedAudioDownloadReturnsFormWithoutDeviceBody(bool sip)
    {
        _scenario.Handler.EnqueueJson("""{"error":"synthetic-detail"}""", HttpStatusCode.NotFound);
        var model = new ProductSpecificViewModel();
        var controller = Product();

        var result = sip ? await controller.DownloadSipAudio(model) : await controller.DownloadAccessAudio(model);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.Same(model, view.Model);
        Assert.Contains("404", model.ErrorMessage);
        Assert.DoesNotContain("synthetic-detail", model.ErrorMessage);
        Assert.Empty(model.ResponseJson);
    }

    [Fact]
    public async Task ConnectedQueriesUpdateSipAndDistinctAudioFlagsOnTheSubmittedForm()
    {
        _scenario.Handler.EnqueueJson("""{"status":2,"in_call":true}""");
        _scenario.Handler.EnqueueJson("""{"file_exists":true}""");
        _scenario.Handler.EnqueueJson("""{"authorized":true,"not_authorized":false,"use_mask":true}""");
        var controller = Product();
        var model = new ProductSpecificViewModel { AccessAudioHasNotAuthorized = true };

        Assert.Same(model, DeviceScenario.Model<ProductSpecificViewModel>(await controller.RefreshSipStatus(model)));
        Assert.Equal(2, model.SipStatusCode);
        Assert.True(model.SipInCall);
        Assert.Same(model, DeviceScenario.Model<ProductSpecificViewModel>(await controller.CheckSipAudio(model)));
        Assert.True(model.SipAudioExists);
        Assert.Same(model, DeviceScenario.Model<ProductSpecificViewModel>(await controller.CheckAccessAudio(model)));
        Assert.True(model.AccessAudioHasAuthorized);
        Assert.False(model.AccessAudioHasNotAuthorized);
        Assert.True(model.AccessAudioHasUseMask);
        Assert.Empty(model.ErrorMessage);
    }

    [Fact]
    public async Task FacialBatchOneByteOverAggregateLimitIsRejectedBeforeUpload()
    {
        var model = new FacialEnrollViewModel { UserIdsCsv = "1,2,3,4,5" };
        foreach (var length in new[] { 5242880, 5242880, 5242880, 5242880, 1 })
            model.BatchFiles.Add(new FormFile(Stream.Null, 0, length, "BatchFiles", "sample.jpg"));

        var view = Assert.IsType<ViewResult>(await Advanced().SetImageList(model));

        Assert.Equal("FacialEnroll", view.ViewName);
        Assert.Same(model, view.Model);
        Assert.Contains("20 MB", model.ErrorMessage);
        Assert.Empty(_scenario.Handler.Requests);
    }

    [Fact]
    public async Task CameraTextResponseDoesNotBecomeAnImage()
    {
        const string body = """{"frame":false}""";
        _scenario.Handler.EnqueueJson(body);

        var model = DeviceScenario.Model<CameraCaptureViewModel>(await Advanced().CameraCapture(new CameraCaptureViewModel()));

        Assert.Equal(body, model.ResponseJson);
        Assert.Empty(model.Base64Image);
    }

    [Fact]
    public async Task EmptySuccessfulInterlockResponseNeedsNoJsonDocument()
    {
        _scenario.Handler.EnqueueJson(string.Empty, HttpStatusCode.NoContent);

        var model = DeviceScenario.Model<NetworkInterlockViewModel>(
            await Advanced().NetworkInterlock(new NetworkInterlockViewModel()));

        Assert.Equal("success", model.ResultStatusType);
        Assert.Empty(model.ResponseJson);
        Assert.Empty(model.ErrorMessage);
    }

    [Fact]
    public async Task DeviceListMapsUnixStringsAndFallsBackForMissingOrMalformedIds()
    {
        _scenario.Handler.EnqueueJson("""
            {"devices":[
              {"name":"A","createdAt":"1700000000","updatedAt":"1700000000123"},
              {"name":"B","id":"invalid","registered_at":false,"created_at":"invalid"}
            ]}
            """);

        var model = DeviceScenario.Model<DeviceListViewModel>(await Devices().Index());

        Assert.Collection(model.Devices,
            first =>
            {
                Assert.Equal(0L, first.Id);
                Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000).LocalDateTime, first.RegisteredAt);
                Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1700000000123).LocalDateTime, first.LastSeenAt);
            },
            second =>
            {
                Assert.Equal(0L, second.Id);
                Assert.Null(second.RegisteredAt);
            });
    }

    [Fact]
    public async Task NoContentIsAnEmptyDeviceListRatherThanAnApiError()
    {
        _scenario.Handler.EnqueueJson(string.Empty, HttpStatusCode.NoContent);

        var model = DeviceScenario.Model<DeviceListViewModel>(await Devices().Index());

        Assert.Empty(model.Devices);
        Assert.Equal("Nenhum dispositivo encontrado.", model.ErrorMessage);
    }

    [Theory]
    [InlineData(false, "403")]
    [InlineData(true, "comunicação")]
    public async Task DeviceAndCameraFailuresDistinguishEmptyHttpErrorsFromTransportFailures(bool transport, string expected)
    {
        _scenario.Handler.Respond = _ => transport
            ? throw new HttpRequestException("synthetic-detail")
            : (HttpStatusCode.Forbidden, string.Empty);

        var list = DeviceScenario.Model<DeviceListViewModel>(await Devices().Index());
        var camera = DeviceScenario.Model<CameraCaptureViewModel>(await Advanced().CameraCapture(new CameraCaptureViewModel()));

        Assert.Empty(list.Devices);
        Assert.Empty(camera.Base64Image);
        Assert.All(new[] { list.ErrorMessage, camera.ErrorMessage }, message =>
        {
            Assert.Contains(expected, message);
            Assert.DoesNotContain("synthetic-detail", message);
        });
    }
}
