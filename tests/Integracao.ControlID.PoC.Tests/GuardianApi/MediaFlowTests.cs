using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Media;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class MediaFlowTests
{
    private static MediaController CreateController(DeviceScenario scenario) =>
        scenario.Attach(new MediaController(scenario.Api, new UploadedFileBase64Encoder(), NullLogger<MediaController>.Instance));

    [Fact]
    public async Task Photo_forms_use_generic_names_and_missing_ids_do_not_trigger_requests()
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        Assert.IsType<NotFoundResult>(controller.Details(null));
        Assert.IsType<NotFoundResult>(controller.Delete(null));
        Assert.IsType<NotFoundResult>(await controller.Download(null));
        Assert.Null(Model<PhotoUploadViewModel>(controller.Upload()).PhotoFile);
        var photo = Model<PhotoViewModel>(controller.Details(37));
        Assert.Equal(37L, photo.UserId);
        Assert.Equal("user-photo.jpg", photo.FileName);
        Assert.Empty(photo.Base64Image);
        var preview = Model<PhotoDeleteViewModel>(controller.Delete(37));
        Assert.Equal(photo.UserId, preview.UserId);
        Assert.Equal(photo.FileName, preview.FileName);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Failed_listing_does_not_present_image_owners_from_error_body()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"images":[37],"detail":"internal-marker"}""", HttpStatusCode.BadRequest);
        var model = Model<PhotoListViewModel>(await CreateController(scenario).Index());
        Assert.Empty(model.Photos);
        Assert.NotEmpty(model.ErrorMessage);
        Assert.DoesNotContain("internal-marker", model.ErrorMessage);
        Assert.Equal("/user_list_images.fcgi", new Uri(Assert.Single(scenario.Handler.Requests).Url).AbsolutePath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_targets_simulated_photo_owner_not_local_row_id(bool accepted)
    {
        using var device = new SqliteTestDatabase();
        var photos = device.Context.Photos;
        photos.AddRange(
            new PhotoLocal { Id = 37, UserId = 9, Base64Image = "AQ==" },
            new PhotoLocal { Id = 9, UserId = 37, Base64Image = "Ag==" });
        await device.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = request =>
        {
            if (!accepted)
                return (HttpStatusCode.Forbidden, """{"detail":"internal-marker"}""");
            using var body = JsonDocument.Parse(request.BodyBytes);
            var owner = body.RootElement.GetProperty("user_id").GetInt64();
            var removed = photos.Where(photo => photo.UserId == owner).ExecuteDelete();
            return (removed == 1 ? HttpStatusCode.OK : HttpStatusCode.NotFound, "{}");
        };

        var controller = CreateController(scenario);
        var redirect = Assert.IsType<RedirectToActionResult>(await controller.DeleteConfirmed(37));
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal(accepted ? "success" : "danger", controller.TempData["StatusType"]);
        Assert.DoesNotContain("internal-marker", Assert.IsType<string>(controller.TempData["StatusMessage"]));
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/user_destroy_image.fcgi", new Uri(request.Url).AbsolutePath);
        Assert.Equal("application/json", request.ContentType);
        using var payload = JsonDocument.Parse(request.BodyBytes);
        Assert.Equal(37L, payload.RootElement.GetProperty("user_id").GetInt64());
        var remaining = await photos.AsNoTracking().OrderBy(photo => photo.UserId).Select(photo => photo.Base64Image)
            .ToArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(accepted ? new[] { "AQ==" } : new[] { "AQ==", "Ag==" }, remaining);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2 * 1024 * 1024 + 1)]
    public async Task Empty_or_oversized_photo_is_rejected_before_transfer(int length)
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        using var stream = new MemoryStream();
        stream.Write([255, 216, 255]);
        stream.SetLength(length);
        stream.Position = 0;
        var input = new PhotoUploadViewModel
        {
            UserId = 37,
            PhotoFile = new FormFile(stream, 0, length, "PhotoFile", "sample.jpg")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/jpeg"
            }
        };
        Assert.Same(input, Model<PhotoUploadViewModel>(await controller.Upload(input)));
        Assert.False(controller.ModelState.IsValid);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Missing_photo_is_rejected_before_any_device_request()
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        var input = new PhotoUploadViewModel { UserId = 37 };
        Assert.Same(input, Model<PhotoUploadViewModel>(await controller.Upload(input)));
        var error = Assert.Single(controller.ModelState[string.Empty]!.Errors);
        Assert.Contains("Selecione um arquivo", error.ErrorMessage);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData(null, 0, "Selecione")]
    [InlineData("empty.mp4", 0, "Selecione")]
    [InlineData("video.txt", 1, "A API oficial de propaganda espera um arquivo MP4.")]
    public async Task Invalid_video_refreshes_state_without_upload_or_activation(string? name, int length, string message)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"video_player":{"custom_video_enabled":"1"}}""");
        using var stream = new MemoryStream(new byte[length]);
        var input = new AdVideoManageViewModel
        {
            EnableAfterUpload = true,
            VideoFile = name is null ? null : new FormFile(stream, 0, length, "VideoFile", name)
        };
        var result = Model<AdVideoManageViewModel>(await CreateController(scenario).UploadAdVideo(input));
        Assert.Equal("danger", result.ResultStatusType);
        Assert.Contains(message, result.ResultMessage);
        Assert.True(result.CustomVideoEnabled);
        AssertVideoQuery(Assert.Single(scenario.Handler.Requests));
    }

    private static void AssertVideoQuery(RecordedHttpRequest request)
    {
        Assert.Equal("POST", request.Method);
        Assert.Equal("/get_configuration.fcgi", new Uri(request.Url).AbsolutePath);
        using var body = JsonDocument.Parse(request.BodyBytes);
        Assert.Empty(body.RootElement.GetProperty("video_player").EnumerateObject());
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("true", true)]
    [InlineData("\"TRUE\"", true)]
    [InlineData("\"0\"", false)]
    [InlineData("null", null)]
    public async Task Ad_mode_reads_device_state_without_changing_it(string value, bool? expected)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("{\"video_player\":{\"custom_video_enabled\":" + value + "}}");
        var model = Model<AdVideoManageViewModel>(await CreateController(scenario).AdMode());
        Assert.Empty(model.ErrorMessage);
        Assert.Equal(expected, model.CustomVideoEnabled);
        AssertVideoQuery(Assert.Single(scenario.Handler.Requests));
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    public async Task Invalid_video_flag_reports_unknown_state_and_a_safe_error(string value)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("{\"video_player\":{\"custom_video_enabled\":" + value + "}}");
        var model = Model<AdVideoManageViewModel>(await CreateController(scenario).AdMode());
        Assert.Null(model.CustomVideoEnabled);
        Assert.NotEmpty(model.ErrorMessage);
        Assert.DoesNotContain(value, model.ErrorMessage);
        AssertVideoQuery(Assert.Single(scenario.Handler.Requests));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Toggle_posts_string_flag_and_displays_refreshed_state_even_after_rejection(bool enabled, bool accepted)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(accepted ? "{}" : """{"detail":"internal-marker"}""",
            accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        scenario.Handler.EnqueueJson("""{"video_player":{"custom_video_enabled":false}}""");
        var model = Model<AdVideoManageViewModel>(await CreateController(scenario).ToggleAdVideo(enabled));
        Assert.Equal(accepted ? "success" : "danger", model.ResultStatusType);
        Assert.False(model.CustomVideoEnabled);
        Assert.DoesNotContain("internal-marker", model.ResultMessage);
        Assert.Equal(accepted ? "{}" : string.Empty, model.LastResponseJson);
        Assert.Equal(2, scenario.Handler.Requests.Count);
        var command = scenario.Handler.Requests[0];
        Assert.Equal("POST", command.Method);
        Assert.Equal("/set_custom_video.fcgi", new Uri(command.Url).AbsolutePath);
        using var body = JsonDocument.Parse(command.BodyBytes);
        Assert.Equal(enabled ? "1" : "0", body.RootElement.GetProperty("custom_video_enabled").GetString());
        AssertVideoQuery(scenario.Handler.Requests[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removal_and_refresh_report_failures_independently(bool removed)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("{}", removed ? HttpStatusCode.OK : HttpStatusCode.Forbidden);
        scenario.Handler.EnqueueJson("""{"video_player":{"custom_video_enabled":1}}""",
            removed ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        var model = Model<AdVideoManageViewModel>(await CreateController(scenario).RemoveAdVideo());
        Assert.Equal(removed ? "success" : "danger", model.ResultStatusType);
        if (removed)
        {
            Assert.NotEmpty(model.ErrorMessage);
            Assert.Null(model.CustomVideoEnabled);
        }
        else
        {
            Assert.Empty(model.ErrorMessage);
            Assert.True(model.CustomVideoEnabled);
        }
        Assert.Equal(2, scenario.Handler.Requests.Count);
        var command = scenario.Handler.Requests[0];
        Assert.Equal("POST", command.Method);
        Assert.Equal("/remove_custom_video.fcgi", new Uri(command.Url).AbsolutePath);
        Assert.Empty(command.BodyBytes);
        AssertVideoQuery(scenario.Handler.Requests[1]);
    }

    [Theory]
    [InlineData("sample.mp4", 0)]
    [InlineData(null, 12)]
    [InlineData("sample.avi", 12)]
    [InlineData("fake.mp4", 12)]
    [InlineData("sample.mp4", 256 * 1024 * 1024 + 1)]
    public async Task Invalid_video_only_refreshes_state(string? name, int declaredLength)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"video_player":{"custom_video_enabled":1}}""");
        var bytes = new byte[12];
        if (name != "fake.mp4")
            "ftyp"u8.CopyTo(bytes.AsSpan(4));
        using var stream = new MemoryStream(bytes);
        var input = new AdVideoManageViewModel
        {
            VideoFile = new FormFile(stream, 0, declaredLength, "VideoFile", name!)
            {
                Headers = new HeaderDictionary(),
                ContentType = "video/mp4"
            }
        };
        Assert.Same(input, Model<AdVideoManageViewModel>(await CreateController(scenario).UploadAdVideo(input)));
        Assert.Equal("danger", input.ResultStatusType);
        Assert.True(input.CustomVideoEnabled);
        AssertVideoQuery(Assert.Single(scenario.Handler.Requests));
    }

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
    [InlineData(12)]
    [InlineData(131084)]
    public async Task Short_nonempty_final_block_is_not_sent_or_activated(int actual)
    {
        var device = new DeviceScenario();
        device.Handler.Respond = request => new Uri(request.Url).AbsolutePath == "/get_configuration.fcgi"
            ? (HttpStatusCode.OK, """{"video_player":{"custom_video_enabled":false}}""")
            : (HttpStatusCode.OK, "{}");
        var bytes = new byte[actual];
        "ftyp"u8.CopyTo(bytes.AsSpan(4));
        using var stream = new MemoryStream(bytes);
        var input = new AdVideoManageViewModel
        {
            EnableAfterUpload = true,
            ChunkSizeKb = 128,
            VideoFile = new FormFile(stream, 0, actual + 1, "VideoFile", "fixture.mp4")
            {
                Headers = new HeaderDictionary(),
                ContentType = "video/mp4"
            }
        };
        var result = Model<AdVideoManageViewModel>(await CreateController(device).UploadAdVideo(input));
        Assert.Equal("danger", result.ResultStatusType);
        Assert.False(result.CustomVideoEnabled);
        Assert.Equal(Enumerable.Repeat("/send_video.fcgi", actual / (128 * 1024)).Append("/get_configuration.fcgi"),
            device.Handler.Requests.Select(request => new Uri(request.Url).AbsolutePath));
    }

    [Theory]
    [InlineData(true, 1, true)]
    [InlineData(false, 1, true)]
    [InlineData(true, 128 * 1024, true)]
    [InlineData(true, 128 * 1024, false)]
    public async Task Video_activates_only_after_last_chunk_succeeds_and_refreshes_state(bool accepted, int lastChunkSize, bool enable)
    {
        var scenario = new DeviceScenario();
        const string finalBlock = """{"block":2}""";
        const string activation = """{"enabled":true}""";
        var activated = accepted && enable;
        scenario.Handler.EnqueueJson("""{"block":1}""");
        scenario.Handler.EnqueueJson(accepted ? finalBlock : "{}", accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        if (activated)
            scenario.Handler.EnqueueJson(activation);
        scenario.Handler.EnqueueJson(activated
            ? """{"video_player":{"custom_video_enabled":"1"}}"""
            : """{"video_player":{"custom_video_enabled":false}}""");

        const int chunk = 128 * 1024;
        var bytes = new byte[chunk + lastChunkSize];
        "ftyp"u8.CopyTo(bytes.AsSpan(4));
        bytes[^1] = 123;
        using var stream = new MemoryStream(bytes);
        var input = new AdVideoManageViewModel
        {
            EnableAfterUpload = enable,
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
        Assert.Equal(activated, input.CustomVideoEnabled);
        if (accepted)
            Assert.Equal(enable ? activation : finalBlock, input.LastResponseJson);
        var requests = scenario.Handler.Requests;
        Assert.Equal(activated ? 4 : 3, requests.Count);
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
        if (activated)
        {
            Assert.Equal("/set_custom_video.fcgi", new Uri(requests[2].Url).AbsolutePath);
            using var activationRequest = JsonDocument.Parse(requests[2].Body);
            Assert.Equal("1", activationRequest.RootElement.GetProperty("custom_video_enabled").GetString());
        }
        Assert.Equal("/get_configuration.fcgi", new Uri(requests[^1].Url).AbsolutePath);
    }
}
