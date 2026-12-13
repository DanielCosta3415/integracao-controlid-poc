using System.Security.Claims;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.OfficialObjects;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class OfficialObjectsControllerTests
{
    private const string SessionDeviceAddressKey = "ControlID_DeviceAddress";

    [Fact]
    public async Task Create_WithInvalidJsonDoesNotInvokeOfficialEndpoint()
    {
        var handler = new RecordingHttpMessageHandler();
        var controller = CreateController(handler, connected: true);

        var result = await controller.Create(new OfficialObjectsViewModel
        {
            SelectedObjectName = "users",
            CreateValuesJson = "{invalid-json"
        });

        var view = Assert.IsType<ViewResult>(result);
        var model = Assert.IsType<OfficialObjectsViewModel>(view.Model);
        Assert.Equal("Index", view.ViewName);
        Assert.Equal("create", model.ActiveSection);
        Assert.NotEmpty(model.ErrorMessage);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Destroy_WithInvalidConfirmationDoesNotInvokeOfficialEndpoint()
    {
        var handler = new RecordingHttpMessageHandler();
        var controller = CreateController(handler, connected: true);

        var result = await controller.Destroy(new OfficialObjectsViewModel
        {
            SelectedObjectName = "users",
            DestroyWhereJson = "{\"users\":{\"id\":101}}",
            DestroyConfirmationPhrase = "wrong"
        });

        var view = Assert.IsType<ViewResult>(result);
        var model = Assert.IsType<OfficialObjectsViewModel>(view.Model);
        Assert.Equal("Index", view.ViewName);
        Assert.Contains(HighImpactOperationGuard.BuildDestroyObjectsConfirmation("users"), model.ErrorMessage);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Load_WithValidFilterInvokesLoadObjectsWithExpectedPayload()
    {
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueJson("{\"users\":[]}");
        var controller = CreateController(handler, connected: true);

        var result = await controller.Load(new OfficialObjectsViewModel
        {
            SelectedObjectName = "users",
            LoadWhereJson = "{\"users\":{\"id\":101}}"
        });

        var view = Assert.IsType<ViewResult>(result);
        var model = Assert.IsType<OfficialObjectsViewModel>(view.Model);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("Index", view.ViewName);
        Assert.Equal("success", model.ResultStatusType);
        Assert.Contains("/load_objects.fcgi", request.Url, StringComparison.OrdinalIgnoreCase);
        using var payload = JsonDocument.Parse(request.Body);
        Assert.Equal("users", payload.RootElement.GetProperty("object").GetString());
        Assert.Equal(101, payload.RootElement.GetProperty("where").GetProperty("users").GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task Operator_CannotLoadSensitiveObject()
    {
        var handler = new RecordingHttpMessageHandler();
        var controller = CreateController(handler, connected: true, role: AppSecurityRoles.Operator);
        Assert.IsType<ForbidResult>(await controller.Load(new OfficialObjectsViewModel { SelectedObjectName = "users" }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Operator_CanLoadOnlyProjectedAreaFields()
    {
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueJson("""{"areas":[{"id":1,"name":"Lobby","other":"not projected"}]}""");
        var controller = CreateController(handler, connected: true, role: AppSecurityRoles.Operator);

        var view = Assert.IsType<ViewResult>(await controller.Load(new OfficialObjectsViewModel { SelectedObjectName = "areas" }));
        var model = Assert.IsType<OfficialObjectsViewModel>(view.Model);
        Assert.Equal("success", model.ResultStatusType);
        Assert.DoesNotContain("other", model.ResponseJson);
        Assert.Single(model.Definitions, definition => definition.Name == "areas");
        using var payload = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.Equal(new[] { "id", "name" }, payload.RootElement.GetProperty("fields").EnumerateArray().Select(field => field.GetString()));
    }

    private static OfficialObjectsController CreateController(RecordingHttpMessageHandler handler, bool connected,
        string role = AppSecurityRoles.Administrator)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "fixture"));
        httpContext.Features.Set<ISessionFeature>(new TestSessionFeature());

        var officialApi = OfficialApiTestFactory.Create(httpContext, handler);
        if (connected)
        {
            httpContext.Session.SetString(SessionDeviceAddressKey, "http://device.local");
            officialApi.SetDeviceSession("http://device.local", "official-session");
        }

        return new OfficialObjectsController(
            officialApi,
            NullLogger<OfficialObjectsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            },
            TempData = new TempDataDictionary(httpContext, new DictionaryTempDataProvider())
        };
    }
}
