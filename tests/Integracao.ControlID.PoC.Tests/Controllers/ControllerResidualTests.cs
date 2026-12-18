using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.Tests.GuardianApi;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Catra;
using Integracao.ControlID.PoC.ViewModels.OfficialApi;
using Integracao.ControlID.PoC.ViewModels.RemoteActions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public sealed class ControllerResidualTests
{
    private readonly DeviceScenario _device = new();

    private OfficialApiController Catalog()
    {
        var seed = new OfficialApiDocumentationSeedCatalog();
        var documentation = new OfficialApiContractDocumentationService(
            seed, new OfficialApiQueryParameterStrategy(seed), new OfficialApiBodyParameterStrategy(seed));
        return _device.Attach(new OfficialApiController(
            new OfficialApiCatalogService(), documentation,
            OfficialApiTestFactory.CreateInvoker(_device.Context, _device.Handler), _device.Api));
    }

    private CatraController Catra() =>
        _device.Attach(new CatraController(_device.Api, NullLogger<CatraController>.Instance));

    [Fact]
    public void UnknownSessionFilterPreservesMethodSelection()
    {
        var expected = new OfficialApiCatalogService().GetAll()
            .Where(endpoint => endpoint.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            .Select(endpoint => endpoint.Id).ToArray();

        var model = Model<OfficialApiIndexViewModel>(Catalog().Index(method: "post", session: "unknown"));

        Assert.NotEmpty(expected);
        Assert.Equal(expected, model.Endpoints.Select(endpoint => endpoint.Id));
        Assert.Equal("unknown", model.SelectedSessionFilter);
        Assert.Empty(_device.Handler.Requests);
    }

    [Fact]
    public async Task UnknownEndpointReturnsNotFoundForBothInvocationRoutes()
    {
        const string id = "synthetic-unknown-endpoint";
        var controller = Catalog();

        Assert.IsType<NotFoundResult>(controller.Invoke(id));
        Assert.IsType<NotFoundResult>(await controller.Invoke(new OfficialApiInvokeViewModel { EndpointId = id }));
        Assert.Empty(_device.Handler.Requests);
    }

    [Fact]
    public async Task InvalidInvocationRebuildsDocumentationWithoutEchoingSessionOrSendingCommand()
    {
        var controller = Catalog();
        controller.ModelState.AddModelError(nameof(OfficialApiInvokeViewModel.RequestBody), "Invalid body");

        var model = Model<OfficialApiInvokeViewModel>(await controller.Invoke(new OfficialApiInvokeViewModel
        {
            EndpointId = "logout",
            DeviceAddress = "http://device.local",
            SessionString = "synthetic-submission"
        }));

        Assert.Equal("logout", model.Endpoint?.Id);
        Assert.NotNull(model.Contract);
        Assert.Equal(string.Empty, model.SessionString);
        Assert.Contains("Revise", model.ErrorMessage);
        Assert.Empty(_device.Handler.Requests);
    }

    [Fact]
    public async Task UntypedNonemptyLogoResponseDoesNotOfferImageOrDeletion()
    {
        var controller = _device.Attach(new LogoController(
            _device.Api, new UploadedFileBase64Encoder(), NullLogger<LogoController>.Instance));
        for (var i = 0; i < 2; i++)
        {
            _device.Handler.EnqueueResponse(new HttpResponseMessage
            {
                Content = new ByteArrayContent([1, 2, 3])
            });
        }

        Assert.IsType<NotFoundResult>(await controller.Details(3));
        Assert.IsType<NotFoundResult>(await controller.Delete(3));
        Assert.Collection(_device.Handler.Requests,
            request => Assert.Equal("/logo.fcgi", new Uri(request.Url).AbsolutePath),
            request => Assert.Equal("/logo.fcgi", new Uri(request.Url).AbsolutePath));
    }

    [Theory]
    [InlineData("remote_enroll")]
    [InlineData("remote_authorization")]
    public async Task DedicatedRemoteActionsAreDiscoverableButCannotUseGenericExecute(string action)
    {
        var controller = _device.Attach(new RemoteActionsController(
            _device.Api, NullLogger<RemoteActionsController>.Instance));
        var item = Model<RemoteActionViewModel>(controller.Details(action));
        Assert.Equal(action, item.Action);
        Assert.NotEmpty(item.DisplayName);

        var result = await controller.Execute(new RemoteActionExecuteViewModel { Action = action });

        Assert.Equal(nameof(controller.Index), Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Empty(_device.Handler.Requests);
    }

    [Fact]
    public async Task CatraKeepsMalformedRowsAndUsesValidAliasesWithoutInventingIdentifiers()
    {
        _device.Handler.Respond = request => (System.Net.HttpStatusCode.OK,
            request.Url.Contains("load_objects.fcgi", StringComparison.Ordinal)
                ? """
                  {"catra_events":[
                    {"direction":"invalid","user_id":"invalid","userId":"17","device_id":false},
                    {"id":"invalid","direction":false,"deviceId":"invalid","time":1700000000}
                  ]}
                  """
                : """{"left_turns":"invalid","leftTurns":7}""");

        var model = Model<CatraEventListViewModel>(await Catra().Index());

        Assert.Equal(7L, model.LeftTurns);
        Assert.Collection(model.CatraEvents,
            timed =>
            {
                Assert.NotNull(timed.Time);
                Assert.Equal(0L, timed.Id);
                Assert.Equal(0, timed.Direction);
                Assert.Null(timed.DeviceId);
            },
            undated =>
            {
                Assert.Null(undated.Time);
                Assert.Equal(0L, undated.Id);
                Assert.Equal(0, undated.Direction);
                Assert.Equal(17L, undated.UserId);
                Assert.Null(undated.DeviceId);
            });
    }

    [Theory]
    [InlineData(null, "clockwise")]
    [InlineData("allow", null)]
    public async Task MissingCatraCommandFieldsNeverTriggerDefaultMovement(string? action, string? direction)
    {
        var controller = Catra();
        var result = await controller.Open(new CatraOpenViewModel
        {
            ActionType = action!,
            AllowDirection = direction!
        });

        Assert.Equal(nameof(controller.Index), Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Empty(_device.Handler.Requests);
    }

    [Fact]
    public async Task OversizedCatraAcknowledgementDoesNotConfirmOrRepeatMovement()
    {
        var response = new HttpResponseMessage { Content = new ByteArrayContent([]) };
        response.Content.Headers.ContentLength = int.MaxValue;
        _device.Handler.EnqueueResponse(response);
        var controller = Catra();

        await controller.Open(new CatraOpenViewModel { ActionType = "relay", Relay = 1 });

        Assert.Contains("execute_actions.fcgi", Assert.Single(_device.Handler.Requests).Url);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.DoesNotContain("Content-Length", Assert.IsType<string>(controller.TempData["StatusMessage"]));
    }
}
