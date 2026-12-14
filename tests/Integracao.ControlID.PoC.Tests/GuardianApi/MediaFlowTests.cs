using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.ViewModels.Media;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class MediaFlowTests
{
    private static MediaController CreateController(DeviceScenario scenario) =>
        scenario.Attach(new MediaController(scenario.Api, new UploadedFileBase64Encoder(), NullLogger<MediaController>.Instance));

    [Fact]
    public async Task Missing_session_blocks_photos_and_video_even_with_address()
    {
        var scenario = new DeviceScenario();
        scenario.Api.ClearDeviceSession();
        var controller = CreateController(scenario);
        Assert.NotEmpty(Model<PhotoListViewModel>(await controller.Index()).ErrorMessage);
        Assert.IsType<NotFoundResult>(await controller.Download(7));
        var input = new PhotoUploadViewModel { UserId = 7 };
        Assert.Same(input, Model<PhotoUploadViewModel>(await controller.Upload(input)));
        Assert.False(controller.ModelState.IsValid);
        controller.ModelState.Clear();
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await controller.DeleteConfirmed(7)).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.NotEmpty(Model<AdVideoManageViewModel>(await controller.AdMode()).ErrorMessage);
        Assert.NotEmpty(Model<AdVideoManageViewModel>(await controller.UploadAdVideo(new())).ErrorMessage);
        Assert.NotEmpty(Model<AdVideoManageViewModel>(await controller.ToggleAdVideo(true)).ErrorMessage);
        Assert.NotEmpty(Model<AdVideoManageViewModel>(await controller.RemoveAdVideo()).ErrorMessage);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Index_deduplicates_and_sorts_image_owners_without_fetching_images()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"images":[{"user_id":"9"},{"id":2},9,"bad"],"other":{"id":8}}""");
        var model = Model<PhotoListViewModel>(await CreateController(scenario).Index());
        Assert.Empty(model.ErrorMessage);
        Assert.Equal(new long[] { 2, 9 }, model.Photos.Select(p => p.UserId));
        Assert.All(model.Photos, photo => Assert.Empty(photo.Base64Image));
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Equal("/user_list_images.fcgi", new Uri(request.Url).AbsolutePath);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Download_streams_only_successful_response_for_selected_user(HttpStatusCode status)
    {
        var scenario = new DeviceScenario();
        using var destination = new MemoryStream();
        scenario.Context.Response.Body = destination;
        byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10];
        using var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new("image/png");
        scenario.Handler.EnqueueResponse(response);

        var result = await CreateController(scenario).Download(37);
        var uri = new Uri(Assert.Single(scenario.Handler.Requests).Url);
        Assert.Equal("/user_get_image.fcgi", uri.AbsolutePath);
        Assert.Equal("37", Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)["user_id"].ToString());
        if (status == HttpStatusCode.OK)
        {
            Assert.IsType<EmptyResult>(result);
            Assert.Equal(bytes, destination.ToArray());
            Assert.Equal("image/png", scenario.Context.Response.ContentType);
            Assert.Contains("user-photo.png", scenario.Context.Response.Headers.ContentDisposition.ToString());
        }
        else
        {
            Assert.IsType<NotFoundResult>(result);
            Assert.Empty(destination.ToArray());
            Assert.Empty(scenario.Context.Response.Headers.ContentDisposition.ToString());
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Upload_uses_generic_multipart_name_and_preserves_form_on_rejection(HttpStatusCode status)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"detail":"internal-marker"}""", status);
        var controller = CreateController(scenario);
        byte[] bytes = [255, 216, 255, 1, 2, 3];
        using var stream = new MemoryStream(bytes);
        var input = new PhotoUploadViewModel
        {
            UserId = 37,
            PhotoFile = new FormFile(stream, 0, bytes.Length, "PhotoFile", "original.jpeg")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/jpeg"
            }
        };

        var result = await controller.Upload(input);
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("/user_set_image.fcgi", new Uri(request.Url).AbsolutePath);
        Assert.Equal("multipart/form-data", request.ContentType);
        Assert.Contains("user_id", request.Body);
        Assert.Contains("\r\n\r\n37\r\n", request.Body);
        Assert.Contains("user-photo.jpg", request.Body);
        Assert.DoesNotContain("original.jpeg", request.Body);
        Assert.True(request.BodyBytes.AsSpan().IndexOf(bytes) >= 0);
        if (status == HttpStatusCode.OK)
        {
            Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
            Assert.Equal("success", controller.TempData["StatusType"]);
        }
        else
        {
            Assert.Same(input, Model<PhotoUploadViewModel>(result));
            var error = Assert.Single(controller.ModelState[string.Empty]!.Errors);
            Assert.NotEmpty(error.ErrorMessage);
            Assert.DoesNotContain("internal-marker", error.ErrorMessage);
            Assert.Null(controller.TempData["StatusType"]);
        }
    }

    [Fact]
    public async Task Jpeg_extension_and_mime_do_not_bypass_signature_check()
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        using var stream = new MemoryStream([1, 2, 3]);
        var input = new PhotoUploadViewModel
        {
            UserId = 7,
            PhotoFile = new FormFile(stream, 0, stream.Length, "PhotoFile", "fake.jpg")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/jpeg"
            }
        };
        Assert.Same(input, Model<PhotoUploadViewModel>(await controller.Upload(input)));
        Assert.False(controller.ModelState.IsValid);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Video_activates_only_after_last_chunk_succeeds_and_refreshes_state(bool accepted)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("{}");
        scenario.Handler.EnqueueJson("{}", accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        if (accepted)
            scenario.Handler.EnqueueJson("{}");
        scenario.Handler.EnqueueJson(accepted
            ? """{"video_player":{"custom_video_enabled":"1"}}"""
            : """{"video_player":{"custom_video_enabled":false}}""");

        const int chunk = 128 * 1024;
        var bytes = new byte[chunk + 1];
        "ftyp"u8.CopyTo(bytes.AsSpan(4));
        bytes[^1] = 123;
        using var stream = new MemoryStream(bytes);
        var input = new AdVideoManageViewModel
        {
            EnableAfterUpload = true,
            ChunkSizeKb = 128,
            VideoFile = new FormFile(stream, 0, bytes.Length, "VideoFile", "sample.mp4")
            {
                Headers = new HeaderDictionary(),
                ContentType = "video/mp4"
            }
        };

        var view = Assert.IsType<ViewResult>(await CreateController(scenario).UploadAdVideo(input));
        Assert.Equal("AdMode", view.ViewName);
        Assert.Same(input, view.Model);
        Assert.Equal(accepted ? "success" : "danger", input.ResultStatusType);
        Assert.Equal(accepted, input.CustomVideoEnabled);
        var requests = scenario.Handler.Requests;
        Assert.Equal(accepted ? 4 : 3, requests.Count);
        for (var i = 0; i < 2; i++)
        {
            var uri = new Uri(requests[i].Url);
            Assert.Equal("/send_video.fcgi", uri.AbsolutePath);
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
            Assert.Equal(i == 0 ? "1" : "2", query["current"].ToString());
            Assert.Equal("2", query["total"].ToString());
        }
        Assert.Equal(bytes[..chunk], requests[0].BodyBytes);
        Assert.Equal(bytes[chunk..], requests[1].BodyBytes);
        if (accepted)
        {
            Assert.Equal("/set_custom_video.fcgi", new Uri(requests[2].Url).AbsolutePath);
            using var enable = JsonDocument.Parse(requests[2].Body);
            Assert.Equal("1", enable.RootElement.GetProperty("custom_video_enabled").GetString());
        }
        Assert.Equal("/get_configuration.fcgi", new Uri(requests[^1].Url).AbsolutePath);
    }
}
