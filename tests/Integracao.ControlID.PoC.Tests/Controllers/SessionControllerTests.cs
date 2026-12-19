using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.Navigation;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.ViewModels.Session;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class SessionControllerTests
{
    private const string SessionDeviceAddressKey = "ControlID_DeviceAddress";
    private const string SessionSessionStringKey = "ControlID_SessionString";

    [Fact]
    public async Task Validate_WithoutActiveSessionDoesNotCallOfficialEndpoint()
    {
        var handler = new RecordingHttpMessageHandler();
        var controller = CreateController(handler);

        var result = await controller.Validate();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(SessionController.Status), redirect.ActionName);
        Assert.Empty(handler.Requests);
        Assert.Equal("warning", controller.TempData["StatusType"]);
    }

    [Theory]
    [InlineData("{\"session_is_valid\":true}", "success")]
    [InlineData("{\"session_is_valid\":0}", "danger")]
    public async Task Validate_MapsOfficialSessionStateToFunctionalStatus(string responseJson, string expectedStatusType)
    {
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueJson(responseJson);
        var controller = CreateController(handler);
        controller.HttpContext.Session.SetString(SessionDeviceAddressKey, "http://device.local");
        OfficialApiTestFactory.Create(controller.HttpContext, handler)
            .SetDeviceSession("http://device.local", "official-session");

        var result = await controller.Validate();

        Assert.IsType<RedirectToActionResult>(result);
        var request = Assert.Single(handler.Requests);
        Assert.Contains("/session_is_valid.fcgi", request.Url, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("session=official-session", request.Url, StringComparison.Ordinal);
        Assert.Equal(expectedStatusType, controller.TempData["StatusType"]);
    }

    [Fact]
    public async Task UnboundToken_IsInactiveAcrossPanelStatusAndValidation()
    {
        using var handler = new RecordingHttpMessageHandler();
        using var controller = CreateController(handler);
        var context = controller.HttpContext;
        context.Session.SetString(SessionDeviceAddressKey, "http://device.local");
        context.Session.SetString(SessionSessionStringKey, "synthetic");
        var shell = new PageShellService(new NavigationCatalogService(), new ControlIdInputSanitizer());

        foreach (var origin in new[] { null, "http://other.local", "http://device.local:8081", "https://device.local" })
        {
            if (origin != null)
                context.Session.SetString("ControlID_SessionDeviceOrigin", origin);
            var panel = shell.BuildConnectionPanel(context);
            Assert.True(panel.IsDeviceConnected);
            Assert.False(panel.IsSessionActive);
            var view = Assert.IsType<ViewResult>(controller.Status());
            Assert.Equal(string.Empty, Assert.IsType<SessionStatusViewModel>(view.Model).SessionString);
            Assert.IsType<RedirectToActionResult>(await controller.Validate());
            Assert.Equal("warning", controller.TempData["StatusType"]);
        }
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Clear_RemovesDeviceAndSessionFromLocalState()
    {
        var handler = new RecordingHttpMessageHandler();
        var controller = CreateController(handler);
        controller.HttpContext.Session.SetString(SessionDeviceAddressKey, "http://device.local");
        controller.HttpContext.Session.SetString("ControlID_ConnectionOrigin", "stub");
        var metadata = new[] { "ControlID_DeviceName", "ControlID_DeviceSerial", "ControlID_DeviceFirmware" };
        foreach (var key in metadata)
            controller.HttpContext.Session.SetString(key, "synthetic");
        OfficialApiTestFactory.Create(controller.HttpContext, handler)
            .SetDeviceSession("http://device.local", "official-session");
        Assert.True(controller.HttpContext.Session.TryGetValue("ControlID_SessionDeviceOrigin", out _));

        var result = controller.Clear();

        Assert.IsType<RedirectToActionResult>(result);
        Assert.False(controller.HttpContext.Session.TryGetValue(SessionDeviceAddressKey, out _));
        Assert.False(controller.HttpContext.Session.TryGetValue(SessionSessionStringKey, out _));
        Assert.False(controller.HttpContext.Session.TryGetValue("ControlID_SessionDeviceOrigin", out _));
        Assert.False(controller.HttpContext.Session.TryGetValue("ControlID_ConnectionOrigin", out _));
        Assert.All(metadata, key => Assert.Null(controller.HttpContext.Session.GetString(key)));
        Assert.Empty(handler.Requests);
    }

    private static SessionController CreateController(RecordingHttpMessageHandler handler)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<ISessionFeature>(new TestSessionFeature());

        return new SessionController(
            OfficialApiTestFactory.Create(httpContext, handler),
            NullLogger<SessionController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            },
            TempData = new TempDataDictionary(httpContext, new DictionaryTempDataProvider())
        };
    }
}
