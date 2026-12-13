using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Callbacks;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.GuardianIngress;

public sealed class CallbackEndpointTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();
    private readonly CallbackSecurityOptions _policy = new();
    private readonly OfficialCallbacksController _official;
    private readonly MonitorWebhookController _legacy;
    private readonly MonitorEventRepository _events;
    private readonly DefaultHttpContext _http = new();

    public CallbackEndpointTests()
    {
        var options = Microsoft.Extensions.Options.Options.Create(_policy);
        var security = new CallbackSecurityEvaluator(options);
        var signatures = new CallbackSignatureValidator(options, NullLogger<CallbackSignatureValidator>.Instance);
        _events = new MonitorEventRepository(_db.Context, NullLogger<MonitorEventRepository>.Instance);
        var ingress = new CallbackIngressService(security, signatures, new CallbackRequestBodyReader(options),
            _events, NullLogger<CallbackIngressService>.Instance);
        var photos = new PhotoRepository(_db.Context, NullLogger<PhotoRepository>.Instance);
        _official = new OfficialCallbacksController(ingress, security, signatures, photos,
            NullLogger<OfficialCallbacksController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = _http }
        };
        _legacy = new MonitorWebhookController(ingress, _events)
        {
            ControllerContext = new ControllerContext { HttpContext = _http },
            TempData = new TempDataDictionary(_http, new DictionaryTempDataProvider())
        };
    }

    public void Dispose() => _db.Dispose();

    private Task<IActionResult> Receive(string path)
    {
        _http.Request.Method = HttpMethods.Post;
        _http.Request.Path = path;
        _http.Request.Body = new MemoryStream("{}"u8.ToArray());
        var token = TestContext.Current.CancellationToken;
        return path switch
        {
            "/new_card.fcgi" => _official.ReceiveIdentificationEvent(token),
            "/device_is_alive.fcgi" => _official.ReceiveAcknowledgedEvent(token),
            "/api/notifications/test" => _official.ReceiveMonitorNotification("test", token),
            "/MonitorWebhook/Receive" => _legacy.Receive(token),
            _ => throw new ArgumentOutOfRangeException(nameof(path))
        };
    }

    [Theory]
    [InlineData("/new_card.fcgi", "identification")]
    [InlineData("/device_is_alive.fcgi", "callback")]
    [InlineData("/api/notifications/test", "monitor:test")]
    [InlineData("/MonitorWebhook/Receive", "legacy-webhook")]
    public async Task Receive_ReturnsProtocolResponseAndStoresOneEvent(string path, string family)
    {
        var response = await Receive(path);
        var item = Assert.Single(await _events.GetAllMonitorEventsAsync());
        Assert.Equal($"{family}:{path}", item.EventType);
        Assert.Equal("{}", item.Payload);
        if (family == "identification")
        {
            var json = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(response).Value);
            Assert.Equal(14, json.GetProperty("result").GetProperty("event").GetInt32());
        }
        else if (family == "legacy-webhook")
        {
            var json = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(response).Value);
            Assert.Equal("received", json.GetProperty("status").GetString());
            Assert.Equal(item.EventId, json.GetProperty("eventId").GetGuid());
        }
        else
        {
            Assert.IsType<OkResult>(response);
        }
    }

    [Theory]
    [InlineData("/new_card.fcgi")]
    [InlineData("/device_is_alive.fcgi")]
    [InlineData("/api/notifications/test")]
    [InlineData("/MonitorWebhook/Receive")]
    public async Task Receive_RejectsUnsignedRequestsWithoutWriting(string path)
    {
        _policy.RequireSignedRequests = true;
        _policy.SharedKey = Guid.NewGuid().ToString("N");
        var result = Assert.IsType<ObjectResult>(await Receive(path));
        Assert.Equal(401, result.StatusCode);
        Assert.Equal("Callback signature headers are missing.", result.Value);
        Assert.Equal(0, await _events.CountMonitorEventsAsync());
    }

    [Fact]
    public async Task LegacyRoutes_PreserveIdAndRequireConfirmationBeforeClearing()
    {
        await Receive("/MonitorWebhook/Receive");
        _db.Context.ChangeTracker.Clear();
        var id = Assert.Single(await _events.GetAllMonitorEventsAsync()).EventId;
        Assert.Equal("OfficialEvents", Assert.IsType<RedirectToActionResult>(_legacy.Index()).ControllerName);
        Assert.IsType<NotFoundResult>(_legacy.Details(null));
        var details = Assert.IsType<RedirectToActionResult>(_legacy.Details(id));
        Assert.Equal("Details", details.ActionName);
        Assert.Equal(id, details.RouteValues!["id"]);
        Assert.IsType<RedirectToActionResult>(await _legacy.Clear(""));
        Assert.Equal(1, await _events.CountMonitorEventsAsync());
        Assert.IsType<RedirectToActionResult>(await _legacy.Clear(HighImpactOperationGuard.ConfirmClearMonitorEvents));
        Assert.Equal(0, await _events.CountMonitorEventsAsync());
        Assert.False(await _events.DeleteMonitorEventAsync(id));
    }

    [Theory]
    [InlineData(true, 403)]
    [InlineData(false, 401)]
    public async Task Image_RejectsBeforeDisclosingExistence(bool blockOrigin, int status)
    {
        _http.Request.Path = "/user_get_image.fcgi";
        if (blockOrigin)
            _policy.AllowedRemoteIps.Add("192.0.2.1");
        _policy.RequireSignedRequests = true;
        _policy.SharedKey = Guid.NewGuid().ToString("N");
        var response = Assert.IsType<ObjectResult>(await _official.GetUserImage(7));
        Assert.Equal(status, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(JsonSerializer.SerializeToElement(response.Value).GetProperty("error").GetString()));
    }

    [Theory]
    [InlineData(" .PNG ", "png")]
    [InlineData("jpg", "jpeg")]
    [InlineData("jpeg", "jpeg")]
    [InlineData("bmp", "bmp")]
    [InlineData("gif", "gif")]
    [InlineData(" ", "jpeg")]
    [InlineData("unknown", "jpeg")]
    public async Task Image_ReturnsLatestForRequestedUserWithSafeName(string format, string expected)
    {
        var now = DateTime.UtcNow;
        _db.Context.Photos.AddRange(
            new PhotoLocal { UserId = 7, Base64Image = "AQ==", CreatedAt = now.AddDays(-1) },
            new PhotoLocal { UserId = 7, Base64Image = "Ag==", CreatedAt = now, Format = format },
            new PhotoLocal { UserId = 8, Base64Image = "Aw==", CreatedAt = now.AddDays(1) });
        await _db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var file = Assert.IsType<FileContentResult>(await _official.GetUserImage(7));
        Assert.Equal(new byte[] { 2 }, file.FileContents);
        Assert.Equal($"image/{expected}", file.ContentType);
        Assert.Equal($"user-photo.{expected}", file.FileDownloadName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid!")]
    public async Task Image_MissingOrUnreadableReturnsNotFound(string content)
    {
        _db.Context.Photos.Add(new PhotoLocal { UserId = 7, Base64Image = content });
        await _db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.IsType<NotFoundResult>(await _official.GetUserImage(8));
        Assert.IsType<NotFoundResult>(await _official.GetUserImage(7));
    }
}
