using System.Net;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Logo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class LogoFlowTests
{
    private static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10, 42];

    private static LogoController CreateController(DeviceScenario scenario) =>
        scenario.Attach(new LogoController(scenario.Api, new UploadedFileBase64Encoder(), NullLogger<LogoController>.Instance));

    private static long Slot(RecordedHttpRequest request) =>
        long.Parse(QueryHelpers.ParseQuery(new Uri(request.Url).Query)["id"].ToString(), System.Globalization.CultureInfo.InvariantCulture);

    private static RecordedHttpRequest AssertRequest(DeviceScenario scenario, string path, long slot)
    {
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(path, new Uri(request.Url).AbsolutePath);
        Assert.Equal(slot, Slot(request));
        return request;
    }

    private static HttpResponseMessage Image(string type, byte[] bytes, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new(type);
        return response;
    }

    private static LogoUploadViewModel UploadInput(MemoryStream stream) => new()
    {
        Id = 8,
        LogoFile = new FormFile(stream, 0, stream.Length, "LogoFile", "sample.png")
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/png"
        }
    };

    [Fact]
    public async Task Missing_session_blocks_reads_upload_and_deletion()
    {
        var scenario = new DeviceScenario();
        scenario.Api.ClearDeviceSession();
        var controller = CreateController(scenario);
        var list = Model<LogoListViewModel>(await controller.Index());
        Assert.NotEmpty(list.ErrorMessage);
        Assert.Empty(list.Logos);
        Assert.IsType<NotFoundResult>(await controller.Details(1));
        Assert.IsType<NotFoundResult>(await controller.Download(1));
        Assert.IsType<NotFoundResult>(await controller.Delete(1));
        using var stream = new MemoryStream(Png);
        var input = UploadInput(stream);
        Assert.Same(input, Model<LogoUploadViewModel>(await controller.Upload(input)));
        Assert.False(controller.ModelState.IsValid);
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await controller.DeleteConfirmed(1)).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Missing_slot_and_new_upload_form_do_not_query_device()
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        Assert.Equal(1L, Model<LogoUploadViewModel>(controller.Upload()).Id);
        Assert.IsType<NotFoundResult>(await controller.Details(null));
        Assert.IsType<NotFoundResult>(await controller.Download(null));
        Assert.IsType<NotFoundResult>(await controller.Delete(null));
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Index_distinguishes_empty_slots_from_unexpected_text_and_total_failure()
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        for (var i = 0; i < 8; i++)
            scenario.Handler.EnqueueJson("unexpected-private-response");
        var unavailable = Model<LogoListViewModel>(await controller.Index());
        Assert.Contains("Verifique a conexão", unavailable.ErrorMessage);
        Assert.DoesNotContain("unexpected-private-response", unavailable.ErrorMessage);
        Assert.Empty(unavailable.Logos);

        var empty = new DeviceScenario();
        for (var i = 0; i < 8; i++)
            empty.Handler.EnqueueResponse(Image("image/png", [], HttpStatusCode.NoContent));
        var available = Model<LogoListViewModel>(await CreateController(empty).Index());
        Assert.Empty(available.ErrorMessage);
        Assert.Equal(8, available.Logos.Count());
        Assert.All(available.Logos, slot => Assert.False(slot.ReadFailed || slot.HasImage));
    }

    [Fact]
    public async Task Index_keeps_eight_ordered_slots_when_one_read_fails()
    {
        var scenario = new DeviceScenario();
        for (var i = 0; i < 8; i++)
            scenario.Handler.EnqueueResponse(Image("image/png", Png, i == 3 ? HttpStatusCode.NotFound : HttpStatusCode.OK));

        var model = Model<LogoListViewModel>(await CreateController(scenario).Index());
        Assert.Empty(model.ErrorMessage);
        var requests = scenario.Handler.Requests;
        Assert.All(requests, request =>
        {
            Assert.Equal("POST", request.Method);
            Assert.Equal("/logo.fcgi", new Uri(request.Url).AbsolutePath);
        });
        var slots = Enumerable.Range(1, 8).Select(i => (long)i).ToArray();
        Assert.Equal(slots, requests.Select(Slot).Order());
        Assert.Equal(slots, model.Logos.Select(logo => logo.Id));
        var failedSlot = Slot(requests[3]);
        Assert.All(model.Logos, logo =>
        {
            Assert.Equal(logo.Id != failedSlot, logo.HasImage);
            Assert.Equal(logo.Id == failedSlot, logo.ReadFailed);
            Assert.Equal(logo.Id == failedSlot ? string.Empty : Convert.ToBase64String(Png), logo.Base64Image);
            Assert.Equal($"logo_slot_{logo.Id}.png", logo.FileName);
        });
    }

    [Fact]
    public async Task Unexpected_binary_content_cannot_be_previewed_or_confirmed_for_deletion()
    {
        var scenario = new DeviceScenario();
        for (var i = 0; i < 2; i++)
            scenario.Handler.EnqueueResponse(Image("application/pdf", "%PDF"u8.ToArray()));
        var controller = CreateController(scenario);
        Assert.IsType<NotFoundResult>(await controller.Details(1));
        Assert.IsType<NotFoundResult>(await controller.Delete(1));
    }

    [Theory]
    [InlineData("image/jpg", "jpg")]
    [InlineData("image/jpeg", "jpg")]
    [InlineData("image/bmp", "bmp")]
    [InlineData("image/png", "png")]
    public async Task Details_and_delete_preview_describe_the_same_slot_without_mutation(string type, string extension)
    {
        var scenario = new DeviceScenario();
        byte[] bytes = [21, 22, 23];
        scenario.Handler.EnqueueResponse(Image(type, bytes));
        scenario.Handler.EnqueueResponse(Image(type, bytes));
        var controller = CreateController(scenario);
        var logo = Model<LogoViewModel>(await controller.Details(4));
        Assert.True(logo.HasImage);
        Assert.Equal(4L, logo.Id);
        Assert.Equal(type, logo.ContentType);
        Assert.Equal(extension, logo.Format);
        Assert.Equal($"logo_slot_4.{extension}", logo.FileName);
        Assert.Equal(bytes, Convert.FromBase64String(logo.Base64Image));
        var preview = Model<LogoDeleteViewModel>(await controller.Delete(4));
        Assert.Equal(logo.Id, preview.Id);
        Assert.Equal(logo.FileName, preview.FileName);
        Assert.Equal(2, scenario.Handler.Requests.Count);
        Assert.All(scenario.Handler.Requests, request =>
        {
            Assert.Equal("/logo.fcgi", new Uri(request.Url).AbsolutePath);
            Assert.Equal(4L, Slot(request));
        });
    }

    [Fact]
    public async Task Empty_image_and_failed_lookup_do_not_offer_details_or_deletion()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueResponse(Image("image/png", []));
        scenario.Handler.EnqueueJson("{}", HttpStatusCode.NotFound);
        var controller = CreateController(scenario);
        Assert.IsType<NotFoundResult>(await controller.Details(3));
        Assert.IsType<NotFoundResult>(await controller.Delete(3));
        Assert.Equal(2, scenario.Handler.Requests.Count);
        Assert.All(scenario.Handler.Requests, request => Assert.Equal("/logo.fcgi", new Uri(request.Url).AbsolutePath));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Download_only_writes_successful_image_and_slot_filename(HttpStatusCode status)
    {
        var scenario = new DeviceScenario();
        using var output = new MemoryStream();
        scenario.Context.Response.Body = output;
        scenario.Handler.EnqueueResponse(Image("image/png", Png, status));
        var result = await CreateController(scenario).Download(6);
        AssertRequest(scenario, "/logo.fcgi", 6);
        var disposition = scenario.Context.Response.Headers.ContentDisposition.ToString();
        if (status == HttpStatusCode.OK)
        {
            Assert.IsType<EmptyResult>(result);
            Assert.Equal(Png, output.ToArray());
            Assert.Equal("image/png", scenario.Context.Response.ContentType);
            Assert.Contains("logo_slot_6.png", disposition);
        }
        else
        {
            Assert.IsType<NotFoundResult>(result);
            Assert.Empty(output.ToArray());
            Assert.Empty(disposition);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Upload_sends_raw_png_and_only_redirects_on_acceptance(bool accepted)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"detail":"internal-marker"}""", accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        var controller = CreateController(scenario);
        using var stream = new MemoryStream(Png);
        var input = UploadInput(stream);
        var result = await controller.Upload(input);
        var request = AssertRequest(scenario, "/logo_change.fcgi", 8);
        Assert.Equal("application/octet-stream", request.ContentType);
        Assert.Equal(Png, request.BodyBytes);
        if (accepted)
        {
            Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
            Assert.Equal("success", controller.TempData["StatusType"]);
        }
        else
        {
            Assert.Same(input, Model<LogoUploadViewModel>(result));
            var error = Assert.Single(controller.ModelState[string.Empty]!.Errors);
            Assert.NotEmpty(error.ErrorMessage);
            Assert.DoesNotContain("internal-marker", error.ErrorMessage);
            Assert.Null(controller.TempData["StatusType"]);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(2 * 1024 * 1024 + 1)]
    public async Task Empty_truncated_or_oversized_png_never_reaches_device(int length)
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        using var stream = new MemoryStream();
        stream.Write(Png);
        stream.SetLength(length);
        stream.Position = 0;
        var input = UploadInput(stream);
        Assert.Same(input, Model<LogoUploadViewModel>(await controller.Upload(input)));
        Assert.False(controller.ModelState.IsValid);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Confirmed_delete_changes_only_the_requested_simulated_slot_on_acceptance(bool accepted)
    {
        using var device = new SqliteTestDatabase();
        var logos = device.Context.Logos;
        logos.AddRange(new LogoLocal { Id = 2, Base64Image = "AQ==" }, new LogoLocal { Id = 5, Base64Image = "Ag==" });
        await device.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = request =>
        {
            if (!accepted)
                return (HttpStatusCode.Forbidden, """{"detail":"internal-marker"}""");
            var slot = Slot(request);
            var removed = logos.Where(logo => logo.Id == slot).ExecuteDelete();
            return (removed == 1 ? HttpStatusCode.OK : HttpStatusCode.NotFound, "{}");
        };

        var controller = CreateController(scenario);
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await controller.DeleteConfirmed(5)).ActionName);
        Assert.Empty(AssertRequest(scenario, "/logo_destroy.fcgi", 5).BodyBytes);
        Assert.Equal(accepted ? "success" : "danger", controller.TempData["StatusType"]);
        Assert.DoesNotContain("internal-marker", Assert.IsType<string>(controller.TempData["StatusMessage"]));
        var remaining = await logos.AsNoTracking().OrderBy(logo => logo.Id).Select(logo => logo.Base64Image)
            .ToArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(accepted ? new[] { "AQ==" } : new[] { "AQ==", "Ag==" }, remaining);
    }
}
