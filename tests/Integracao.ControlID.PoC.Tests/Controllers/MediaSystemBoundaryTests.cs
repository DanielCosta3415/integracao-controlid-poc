using System.Net;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.Tests.GuardianApi;
using Integracao.ControlID.PoC.ViewModels.AdvancedOfficial;
using Integracao.ControlID.PoC.ViewModels.Media;
using Integracao.ControlID.PoC.ViewModels.System;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class MediaSystemBoundaryTests
{
    [Theory]
    [InlineData("photo")]
    [InlineData("vpn")]
    [InlineData("export")]
    public async Task Device_failure_after_headers_aborts_instead_of_replacing_the_response(string download)
    {
        var device = new DeviceScenario();
        var lifetime = new RequestLifetime();
        device.Context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        device.Context.Features.Set<IHttpResponseFeature>(new StartedResponse());
        device.Handler.EnqueueJson("{}", HttpStatusCode.NotFound);

        var result = download switch
        {
            "photo" => await Media(device).Download(42),
            "vpn" => await SystemActions(device).DownloadVpnFile(),
            "export" => await device.Attach(new AdvancedOfficialController(
                device.Api, new UploadedFileBase64Encoder(), NullLogger<AdvancedOfficialController>.Instance))
                .ExportObjects(new ExportObjectsViewModel { ObjectName = "users" }),
            _ => throw new ArgumentOutOfRangeException(nameof(download))
        };

        Assert.IsType<EmptyResult>(result);
        Assert.True(lifetime.Aborted);
        Assert.Single(device.Handler.Requests);
    }

    [Fact]
    public async Task Vpn_download_when_request_lifetime_is_unavailable_redirects_without_exposing_details()
    {
        var device = new DeviceScenario();
        device.Context.Features.Set<IHttpRequestLifetimeFeature>(new UnavailableLifetime());
        var controller = SystemActions(device);

        var redirect = Assert.IsType<RedirectToActionResult>(await controller.DownloadVpnFile());

        Assert.Equal(nameof(SystemController.Vpn), redirect.ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        var message = Assert.IsType<string>(controller.TempData["StatusMessage"]);
        Assert.Contains("OpenVPN", message);
        Assert.DoesNotContain("fixture-private-detail", message);
        Assert.Empty(device.Handler.Requests);
    }

    [Fact]
    public async Task Vpn_update_keeps_acknowledgement_but_skips_refresh_if_session_disappears()
    {
        var device = new DeviceScenario();
        device.Handler.Respond = _ =>
        {
            device.Api.ClearDeviceSession();
            return (HttpStatusCode.OK, string.Empty);
        };
        var input = new SystemVpnViewModel { Enabled = true, LoginEnabled = false };

        var model = Model<SystemVpnViewModel>(await SystemActions(device).Vpn(input));

        Assert.Equal("success", model.ResultStatusType);
        Assert.Contains("sem corpo de resposta", model.LastResponseJson);
        Assert.Empty(model.InformationJson);
        Assert.Null(model.StatusCode);
        var request = Assert.Single(device.Handler.Requests);
        Assert.Equal("/set_vpn_information.fcgi", new Uri(request.Url).AbsolutePath);
    }

    [Fact]
    public async Task Vpn_empty_information_does_not_discard_status_or_file_state()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(string.Empty);
        device.Handler.EnqueueJson("""{"status":"8"}""");
        device.Handler.EnqueueJson("""{"has_file":false}""");

        var model = Model<SystemVpnViewModel>(await SystemActions(device).Vpn());

        Assert.Empty(model.InformationJson);
        Assert.Equal(8, model.StatusCode);
        Assert.False(model.HasFile);
        Assert.Empty(model.ErrorMessage);
    }

    [Fact]
    public async Task Png_upload_preserves_bytes_and_type_but_replaces_original_name()
    {
        var device = new DeviceScenario();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        using var stream = new MemoryStream(png);
        var input = new PhotoUploadViewModel
        {
            UserId = 42,
            PhotoFile = new FormFile(stream, 0, stream.Length, "PhotoFile", "fixture-private.PNG")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/png"
            }
        };

        var redirect = Assert.IsType<RedirectToActionResult>(await Media(device).Upload(input));

        Assert.Equal(nameof(MediaController.Index), redirect.ActionName);
        var request = Assert.Single(device.Handler.Requests);
        Assert.Equal("multipart/form-data", request.ContentType);
        Assert.Contains("user-photo.png", request.Body);
        Assert.Contains("image/png", request.Body);
        Assert.DoesNotContain("fixture-private", request.Body);
        var boundary = request.Body.Split("\r\n", 2)[0];
        Assert.StartsWith("--", boundary);
        using var body = new MemoryStream(request.BodyBytes);
        var reader = new Microsoft.AspNetCore.WebUtilities.MultipartReader(boundary[2..], body);
        var ct = TestContext.Current.CancellationToken;
        var images = new List<byte[]>();
        while (await reader.ReadNextSectionAsync(ct) is { } section)
        {
            if (section.ContentType != "image/png")
                continue;
            Assert.Contains("user-photo.png", section.ContentDisposition);
            using var image = new MemoryStream();
            await section.Body.CopyToAsync(image, ct);
            images.Add(image.ToArray());
        }
        Assert.Equal(png, Assert.Single(images));
    }

    [Theory]
    [InlineData("upload", "/send_video.fcgi")]
    [InlineData("disable", "/set_custom_video.fcgi")]
    [InlineData("remove", "/remove_custom_video.fcgi")]
    public async Task Video_command_without_response_body_refreshes_state_without_extra_writes(
        string operation, string endpoint)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(string.Empty);
        device.Handler.EnqueueJson("""{"video_player":{"custom_video_enabled":"0"}}""");
        var controller = Media(device);
        var bytes = new byte[16];
        "ftyp"u8.CopyTo(bytes.AsSpan(4));
        using var stream = new MemoryStream(bytes);
        var result = operation switch
        {
            "upload" => await controller.UploadAdVideo(new AdVideoManageViewModel
            {
                EnableAfterUpload = false,
                ChunkSizeKb = 128,
                VideoFile = new FormFile(stream, 0, stream.Length, "VideoFile", "fixture.mp4")
                {
                    Headers = new HeaderDictionary(),
                    ContentType = "video/mp4"
                }
            }),
            "disable" => await controller.ToggleAdVideo(false),
            "remove" => await controller.RemoveAdVideo(),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        var model = Model<AdVideoManageViewModel>(result);
        Assert.Equal("success", model.ResultStatusType);
        Assert.Contains("sem corpo de resposta", model.LastResponseJson);
        Assert.False(model.CustomVideoEnabled);
        Assert.Collection(device.Handler.Requests,
            command => Assert.Equal(endpoint, new Uri(command.Url).AbsolutePath),
            refresh => Assert.Equal("/get_configuration.fcgi", new Uri(refresh.Url).AbsolutePath));
    }

    private static MediaController Media(DeviceScenario device) =>
        device.Attach(new MediaController(device.Api, new UploadedFileBase64Encoder(), NullLogger<MediaController>.Instance));

    private static SystemController SystemActions(DeviceScenario device) =>
        device.Attach(new SystemController(device.Api, new ControlIdSystemClient(device.Api),
            new UploadedFileBase64Encoder(), NullLogger<SystemController>.Instance));

    private sealed class StartedResponse : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private sealed class RequestLifetime : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public bool Aborted { get; private set; }
        public void Abort() => Aborted = true;
    }

    private sealed class UnavailableLifetime : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted
        {
            get => throw new IOException("fixture-private-detail");
            set => throw new NotSupportedException();
        }

        public void Abort() => throw new NotSupportedException();
    }
}
