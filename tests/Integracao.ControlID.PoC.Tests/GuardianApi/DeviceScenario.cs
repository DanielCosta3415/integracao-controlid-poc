using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

internal sealed class DeviceScenario
{
    internal DefaultHttpContext Context { get; } = new();
    internal RecordingHttpMessageHandler Handler { get; } = new();
    internal OfficialControlIdApiService Api { get; }

    internal DeviceScenario(bool connected = true)
    {
        Context.Features.Set<ISessionFeature>(new TestSessionFeature());
        Api = OfficialApiTestFactory.Create(Context, Handler);
        if (connected)
        {
            const string address = "http://device.local";
            Context.Session.SetString("ControlID_DeviceAddress", address);
            Api.SetDeviceSession(address, "test-session");
        }
    }

    internal T Attach<T>(T controller) where T : Controller
    {
        controller.ControllerContext = new ControllerContext { HttpContext = Context };
        controller.TempData = new TempDataDictionary(Context, new DictionaryTempDataProvider());
        return controller;
    }

    internal static T Model<T>(IActionResult result) =>
        Assert.IsType<T>(Assert.IsType<ViewResult>(result).Model);

}
