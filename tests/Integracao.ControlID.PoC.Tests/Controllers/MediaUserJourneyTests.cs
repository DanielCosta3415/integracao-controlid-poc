using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.Tests.GuardianApi;
using Integracao.ControlID.PoC.ViewModels.Media;
using Integracao.ControlID.PoC.ViewModels.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class MediaUserJourneyTests
{
    [Theory]
    [InlineData(true, "/user_destroy_image.fcgi")]
    [InlineData(false, "/destroy_objects.fcgi")]
    public async Task Delete_WhenFeedbackStorageFails_DoesNotRepeatDeviceRequest(bool photo, string path)
    {
        var device = new DeviceScenario();
        Controller controller = photo ? Media(device) : Users(device);
        controller.TempData = new TempDataDictionary(device.Context, new FeatureJourneyTests.FailFirstLoadProvider());
        var result = controller is MediaController media
            ? await media.DeleteConfirmed(42)
            : await ((UsersController)controller).DeleteConfirmed(42);

        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.DoesNotContain("fixture-private-detail", Assert.IsType<string>(controller.TempData["StatusMessage"]));
        var request = Assert.Single(device.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(path, new Uri(request.Url).AbsolutePath);
    }

    private sealed class UnreadablePhoto : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("private-fixture"));
    }

    [Fact]
    public async Task Photo_read_error_keeps_form_and_stops_before_device_request()
    {
        var device = new DeviceScenario();
        var media = Media(device);
        using var stream = new UnreadablePhoto();
        var input = new PhotoUploadViewModel
        {
            UserId = 42,
            PhotoFile = new FormFile(stream, 0, 10, "PhotoFile", "sample.jpg")
        };
        Assert.Same(input, Model<PhotoUploadViewModel>(await media.Upload(input)));
        var error = Assert.Single(media.ModelState[string.Empty]!.Errors);
        Assert.Equal("Erro de leitura do arquivo selecionado. Tente novamente.", error.ErrorMessage);
        Assert.Empty(device.Handler.Requests);
    }

    private static UsersController Users(DeviceScenario device) =>
        device.Attach(new UsersController(device.Api, NullLogger<UsersController>.Instance));

    private static MediaController Media(DeviceScenario device) =>
        device.Attach(new MediaController(device.Api, new UploadedFileBase64Encoder(), NullLogger<MediaController>.Instance));

    [Fact]
    public async Task User_list_sorts_names_and_tolerates_malformed_optional_fields()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""
            {"users":[
              {"id":"bad","name":"Zulu","begin_time":"unknown","user_type_id":"invalid"},
              {"id":42,"name":"Alpha","beginTime":"172800","user_type_id":2}
            ]}
            """);

        var list = Model<UserListViewModel>(await Users(device).Index());
        Assert.Collection(list.Users,
            first =>
            {
                Assert.Equal("Alpha", first.Name);
                Assert.Equal(42L, first.Id);
                Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(172800).LocalDateTime, first.BeginTime);
            },
            second =>
            {
                Assert.Equal("Zulu", second.Name);
                Assert.Null(second.BeginTime);
            });
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{"users":{}}""")]
    public async Task Missing_user_collection_has_an_explicit_empty_state(string body)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(body);
        var list = Model<UserListViewModel>(await Users(device).Index());
        Assert.Empty(list.Users);
        Assert.NotEmpty(list.ErrorMessage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(42L)]
    public async Task Missing_target_never_opens_a_different_users_form(long? id)
    {
        var device = new DeviceScenario();
        device.Handler.Respond = _ => (HttpStatusCode.OK, """{"users":[{"id":99}]}""");
        var controller = Users(device);
        Assert.IsType<NotFoundResult>(await controller.Details(id));
        Assert.IsType<NotFoundResult>(await controller.Edit(id));
        Assert.IsType<NotFoundResult>(await controller.Delete(id));
        Assert.Equal(id.HasValue ? 3 : 0, device.Handler.Requests.Count);
    }

    [Fact]
    public async Task Creation_sends_optional_fields_and_only_the_device_hash_to_create_objects()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""{"password":"fixture-hash","salt":"fixture-salt"}""");
        device.Handler.EnqueueJson("""{"ids":[42]}""");
        var controller = Users(device);
        var input = new UserEditViewModel
        {
            Name = "Fixture",
            Registration = "A42",
            Email = "fixture@example.invalid",
            Phone = "00000000",
            Status = "active",
            Password = Guid.NewGuid().ToString()
        };

        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await controller.Create(input)).ActionName);
        Assert.Equal("success", controller.TempData["StatusType"]);
        Assert.All(device.Handler.Requests, request => Assert.DoesNotContain(input.Password, Uri.UnescapeDataString(request.Url)));
        Assert.Collection(device.Handler.Requests,
            hash => Assert.Equal("/user_hash_password.fcgi", new Uri(hash.Url).AbsolutePath),
            create =>
            {
                Assert.Equal("/create_objects.fcgi", new Uri(create.Url).AbsolutePath);
                Assert.DoesNotContain(input.Password, create.Body);
                using var payload = JsonDocument.Parse(create.Body);
                Assert.Equal("users", payload.RootElement.GetProperty("object").GetString());
                var row = Assert.Single(payload.RootElement.GetProperty("values").EnumerateArray());
                Assert.Equal(input.Email, row.GetProperty("email").GetString());
                Assert.Equal(input.Phone, row.GetProperty("phone").GetString());
                Assert.Equal(input.Status, row.GetProperty("status").GetString());
                Assert.Equal("fixture-hash", row.GetProperty("password").GetString());
                Assert.Equal("fixture-salt", row.GetProperty("salt").GetString());
            });
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.OK)]
    public async Task Failed_or_empty_hash_response_blocks_edit(HttpStatusCode status)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("", status);
        var controller = Users(device);
        var input = new UserEditViewModel { Id = 42, Password = Guid.NewGuid().ToString() };
        Assert.Same(input, Model<UserEditViewModel>(await controller.Edit(42, input)));
        Assert.False(controller.ModelState.IsValid);
        Assert.Equal("/user_hash_password.fcgi", new Uri(Assert.Single(device.Handler.Requests).Url).AbsolutePath);
    }

    [Fact]
    public async Task Invalid_forms_preserve_input_without_device_requests()
    {
        var device = new DeviceScenario();
        var users = Users(device);
        users.ModelState.AddModelError("Name", "Required");
        var user = new UserEditViewModel { Id = 42 };
        Assert.Same(user, Model<UserEditViewModel>(await users.Create(user)));
        Assert.Same(user, Model<UserEditViewModel>(await users.Edit(42, user)));

        var media = Media(device);
        media.ModelState.AddModelError("UserId", "Required");
        var photo = new PhotoUploadViewModel();
        Assert.Same(photo, Model<PhotoUploadViewModel>(await media.Upload(photo)));
        Assert.Empty(device.Handler.Requests);
    }

    [Fact]
    public async Task Empty_photo_response_returns_an_empty_list()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("");
        var list = Model<PhotoListViewModel>(await Media(device).Index());
        Assert.Empty(list.Photos);
        Assert.True(string.IsNullOrEmpty(list.ErrorMessage));
    }

    [Fact]
    public async Task Photo_listing_deduplicates_owners_and_ignores_non_scalar_identifiers()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""
            {"images":[{"user_id":null,"id":"42"},{"id":false},{"user_id":"7"},42],"metadata":{"id":99}}
            """);
        var list = Model<PhotoListViewModel>(await Media(device).Index());
        Assert.Equal(new long[] { 7, 42 }, list.Photos.Select(photo => photo.UserId));
    }

    [Theory]
    [InlineData("image/bmp", "bmp")]
    [InlineData("image/gif", "gif")]
    [InlineData("image/jpeg", "jpg")]
    [InlineData("application/octet-stream", "jpg")]
    [InlineData(null, "jpg")]
    public async Task Download_streams_bytes_under_generic_name(string? mime, string extension)
    {
        var device = new DeviceScenario();
        byte[] bytes = [1, 2, 3, 4];
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        if (mime != null)
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        device.Handler.EnqueueResponse(response);
        using var output = new MemoryStream();
        device.Context.Response.Body = output;

        Assert.IsType<EmptyResult>(await Media(device).Download(42));
        Assert.Equal(bytes, output.ToArray());
        var disposition = ContentDispositionHeaderValue.Parse(device.Context.Response.Headers.ContentDisposition.ToString());
        Assert.Equal("user-photo." + extension, disposition.FileNameStar);
        Assert.Equal("attachment", disposition.DispositionType);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"video_player":{}}""")]
    [InlineData("""{"video_player":{"custom_video_enabled":1.5}}""")]
    public async Task Unknown_video_state_is_not_reported_as_disabled(string body)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(body);
        var model = Model<AdVideoManageViewModel>(await Media(device).AdMode());
        Assert.Null(model.CustomVideoEnabled);
    }

    [Fact]
    public async Task Invalid_video_form_only_refreshes_device_state()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""{"video_player":{"custom_video_enabled":true}}""");
        var controller = Media(device);
        controller.ModelState.AddModelError("ChunkSizeKb", "Invalid");
        var input = new AdVideoManageViewModel { EnableAfterUpload = true };
        var view = Assert.IsType<ViewResult>(await controller.UploadAdVideo(input));
        Assert.Equal("AdMode", view.ViewName);
        Assert.Same(input, view.Model);
        Assert.True(input.CustomVideoEnabled);
        Assert.Equal("/get_configuration.fcgi", new Uri(Assert.Single(device.Handler.Requests).Url).AbsolutePath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Truncated_video_or_rejected_activation_reports_failure_and_refreshes_state(bool truncated)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("{}");
        if (!truncated)
            device.Handler.EnqueueJson("{}", HttpStatusCode.BadRequest);
        device.Handler.EnqueueJson("""{"video_player":{"custom_video_enabled":false}}""");

        var bytes = new byte[128 * 1024];
        "ftyp"u8.CopyTo(bytes.AsSpan(4));
        using var stream = new MemoryStream(bytes);
        var input = new AdVideoManageViewModel
        {
            ChunkSizeKb = 128,
            EnableAfterUpload = true,
            VideoFile = new FormFile(stream, 0, truncated ? bytes.Length + 1 : bytes.Length, "VideoFile", "sample.mp4")
            {
                Headers = new HeaderDictionary(),
                ContentType = "video/mp4"
            }
        };

        var model = Model<AdVideoManageViewModel>(await Media(device).UploadAdVideo(input));
        Assert.Equal("danger", model.ResultStatusType);
        Assert.False(model.CustomVideoEnabled);
        var paths = device.Handler.Requests.Select(request => new Uri(request.Url).AbsolutePath);
        Assert.Equal(truncated
            ? new[] { "/send_video.fcgi", "/get_configuration.fcgi" }
            : new[] { "/send_video.fcgi", "/set_custom_video.fcgi", "/get_configuration.fcgi" }, paths);
    }
}
