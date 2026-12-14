using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.AdvancedOfficial;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class AdvancedOfficialControllerTests
{
    private readonly RecordingHttpMessageHandler _http = new();

    private AdvancedOfficialController Create(bool connected = true)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<ISessionFeature>(new TestSessionFeature());
        context.Request.Method = HttpMethods.Post;
        var api = OfficialApiTestFactory.Create(context, _http);
        if (connected)
        {
            const string address = "http://device.local";
            context.Session.SetString("ControlID_DeviceAddress", address);
            api.SetDeviceSession(address, Guid.NewGuid().ToString("N"));
        }
        return new AdvancedOfficialController(api, new(), NullLogger<AdvancedOfficialController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private static FormFile Photo(byte marker = 1)
    {
        byte[] bytes = [0xff, 0xd8, 0xff, marker];
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "fixture.jpg")
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/jpeg"
        };
    }

    private RecordedHttpRequest Request(string name)
    {
        var request = Assert.Single(_http.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal($"/{name}.fcgi", new Uri(request.Url).AbsolutePath);
        return request;
    }

    [Theory]
    [InlineData("export_objects")]
    [InlineData("save_screenshot")]
    [InlineData("remote_led_control")]
    [InlineData("set_network_interlock")]
    [InlineData("user_get_image_list")]
    [InlineData("user_set_image_list")]
    [InlineData("user_test_image")]
    public async Task Actions_RequireSessionAndKeepRemoteErrorsPrivate(string endpoint)
    {
        var disconnected = Create(false);
        var error = await Submit(disconnected, endpoint);
        Assert.Contains("conectar", error);
        Assert.Empty(_http.Requests);

        var controller = Create();
        if (endpoint != "user_test_image")
        {
            controller.ModelState.AddModelError("fixture", "invalid");
            await Submit(controller, endpoint);
            Assert.Empty(_http.Requests);
            controller.ModelState.Clear();
        }

        _http.EnqueueJson("""{"error":"internal-fixture-detail"}""", HttpStatusCode.BadRequest);
        error = await Submit(controller, endpoint);
        Request(endpoint);
        Assert.NotEmpty(error);
        Assert.DoesNotContain("internal-fixture-detail", error);
    }

    private static async Task<string> Submit(AdvancedOfficialController controller, string endpoint)
    {
        var face = new FacialEnrollViewModel { BatchFiles = [Photo()], TestFile = Photo() };
        var result = endpoint switch
        {
            "export_objects" => await controller.ExportObjects(new()),
            "save_screenshot" => await controller.CameraCapture(new()),
            "remote_led_control" => await controller.RemoteLedControl(new()),
            "set_network_interlock" => await controller.NetworkInterlock(new()),
            "user_get_image_list" => await controller.GetImageList(face),
            "user_set_image_list" => await controller.SetImageList(face),
            "user_test_image" => await controller.TestImage(face),
            _ => throw new ArgumentOutOfRangeException(nameof(endpoint))
        };
        return Assert.IsType<ViewResult>(result).Model switch
        {
            ExportObjectsViewModel m => m.ErrorMessage,
            CameraCaptureViewModel m => m.ErrorMessage,
            RemoteLedControlViewModel m => m.ErrorMessage,
            NetworkInterlockViewModel m => m.ErrorMessage,
            FacialEnrollViewModel m => m.ErrorMessage,
            _ => throw new InvalidOperationException()
        };
    }

    [Fact]
    public async Task Export_StreamsResponseWithoutRenderingView()
    {
        using var stream = new MemoryStream();
        var controller = Create();
        controller.Response.Body = stream;
        byte[] content = [80, 75, 3, 4, 0, 255];
        EnqueueBytes(content, "application/zip");

        Assert.IsType<EmptyResult>(await controller.ExportObjects(new() { ObjectName = "cards" }));

        Assert.Equal(content, stream.ToArray());
        Assert.Contains("attachment", controller.Response.Headers.ContentDisposition.ToString());
        using var body = JsonDocument.Parse(Request("export_objects").Body);
        Assert.Equal("cards", body.RootElement.GetProperty("object").GetString());
    }

    private void EnqueueBytes(byte[] bytes, string mime)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(mime);
        _http.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    [Theory]
    [InlineData("image/jpeg", "image/jpeg")]
    [InlineData("image/png", "image/png")]
    [InlineData("image/bmp", "image/bmp")]
    [InlineData("image/gif", "image/gif")]
    [InlineData("application/octet-stream", "image/png")]
    public async Task Capture_PreservesBytesWithAllowedPreviewType(string mime, string expected)
    {
        byte[] content = [1, 2, 255];
        EnqueueBytes(content, mime);
        var model = new CameraCaptureViewModel();
        await Create().CameraCapture(model);
        using var body = JsonDocument.Parse(Request("save_screenshot").Body);
        Assert.Equal(model.Camera, body.RootElement.GetProperty("camera").GetString());
        Assert.Equal(model.FrameType, body.RootElement.GetProperty("frame_type").GetString());
        Assert.Equal("success", model.ResultStatusType);
        Assert.Equal(expected, model.ImageContentType);
        Assert.Equal(content, Convert.FromBase64String(model.Base64Image));
    }

    [Fact]
    public async Task GetImages_NormalizesPositiveDistinctIdsInInputOrder()
    {
        var model = new FacialEnrollViewModel { UserIdsCsv = " 7, 1,abc,-2,0,,7" };
        _http.EnqueueJson("""{"images":[]}""");
        await Create().GetImageList(model);
        using var body = JsonDocument.Parse(Request("user_get_image_list").Body);
        Assert.Equal(new long[] { 7, 1 }, body.RootElement.GetProperty("user_ids").Deserialize<long[]>());
        Assert.Contains("images", model.GetListResponseJson);
    }

    [Fact]
    public async Task SetImages_PreservesPairingOfUniqueIdsAndFiles()
    {
        var model = new FacialEnrollViewModel
        {
            UserIdsCsv = "7,1",
            BatchFiles = [Photo(1), Photo(2)],
            MatchDuplicates = true
        };
        _http.EnqueueJson("""{"accepted":2}""");
        await Create().SetImageList(model);
        using var body = JsonDocument.Parse(Request("user_set_image_list").Body);
        Assert.True(body.RootElement.GetProperty("match").GetBoolean());
        var images = body.RootElement.GetProperty("user_images");
        Assert.Equal(2, images.GetArrayLength());
        Assert.Equal(7, images[0].GetProperty("user_id").GetInt64());
        Assert.Equal(1, images[1].GetProperty("user_id").GetInt64());
        Assert.Equal(new byte[] { 255, 216, 255, 1 }, images[0].GetProperty("image").GetBytesFromBase64());
        Assert.Equal(new byte[] { 255, 216, 255, 2 }, images[1].GetProperty("image").GetBytesFromBase64());
        Assert.Contains("accepted", model.SetListResponseJson);
    }

    [Theory]
    [InlineData("0,-1,abc", 1)]
    [InlineData("1", 0)]
    [InlineData("1,1", 2)]
    [InlineData("1,2", 1)]
    [InlineData("1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21", 21)]
    public async Task InvalidBatch_NoPartialUpload(string ids, int count)
    {
        var model = new FacialEnrollViewModel { UserIdsCsv = ids };
        for (var i = 0; i < count; i++)
            model.BatchFiles.Add(Photo());
        await Create().SetImageList(model);
        Assert.NotEmpty(model.ErrorMessage);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task TestImage_RejectsMissingFileAndAcceptsSyntheticJpeg()
    {
        var controller = Create();
        var empty = new FacialEnrollViewModel();
        await controller.TestImage(empty);
        Assert.Contains("JPG", empty.ErrorMessage);
        Assert.Empty(_http.Requests);
        var model = new FacialEnrollViewModel { TestFile = Photo() };
        _http.EnqueueJson("""{"quality":1}""");
        await controller.TestImage(model);
        Assert.Contains("quality", model.TestResponseJson);
        var request = Request("user_test_image");
        Assert.Equal("application/octet-stream", request.ContentType);
        Assert.Equal(new byte[] { 255, 216, 255, 1 }, request.BodyBytes);
    }

    [Fact]
    public async Task RemoteLed_SendsNestedColorAndEvent()
    {
        _http.EnqueueJson("""{"ok":true}""");
        var model = new RemoteLedControlViewModel();
        await Create().RemoteLedControl(model);
        using var body = JsonDocument.Parse(Request("remote_led_control").Body);
        var box = body.RootElement.GetProperty("sec_box");
        Assert.Equal(model.Color, box.GetProperty("color").GetString());
        Assert.Equal(model.Event, box.GetProperty("event").GetInt32());
        Assert.Equal("success", model.ResultStatusType);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task Interlock_MapsEachFlagIndependently(bool enabled, bool api, bool rex)
    {
        _http.EnqueueJson("""{"ok":true}""");
        var model = new NetworkInterlockViewModel { InterlockEnabled = enabled, ApiBypassEnabled = api, RexBypassEnabled = rex };
        await Create().NetworkInterlock(model);
        using var body = JsonDocument.Parse(Request("set_network_interlock").Body);
        Assert.Equal(enabled ? 1 : 0, body.RootElement.GetProperty("interlock_enabled").GetInt32());
        Assert.Equal(api ? 1 : 0, body.RootElement.GetProperty("api_bypass_enabled").GetInt32());
        Assert.Equal(rex ? 1 : 0, body.RootElement.GetProperty("rex_bypass_enabled").GetInt32());
        Assert.Equal("success", model.ResultStatusType);
    }
}
