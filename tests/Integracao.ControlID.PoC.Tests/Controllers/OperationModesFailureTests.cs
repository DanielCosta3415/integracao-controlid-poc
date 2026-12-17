using System.Net;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.OperationModes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class OperationModesFailureTests
{
    // JsonDocument accepts an escaped lone surrogate until the string is read.
    private const string UnreadableDevice = """{"devices":[{"id":31,"name":"\uD800","ip":"https://hub.invalid"}]}""";
    private const string MatchingDevice = """{"devices":[{"id":31,"name":"hub","ip":"https://hub.invalid"}]}""";

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, null)]
    [InlineData(true, true, 31L)]
    public async Task Enterprise_UnreadableServerResponse_RequiresExplicitReuse(
        bool initiallyAbsent, bool recovered, long? candidate)
    {
        using var db = new SqliteTestDatabase();
        var lookups = 0;
        var handler = new RecordingHttpMessageHandler
        {
            Respond = request => new Uri(request.Url).AbsolutePath switch
            {
                "/load_objects.fcgi" when ++lookups == 1 && initiallyAbsent => (HttpStatusCode.OK, """{"devices":[]}"""),
                "/load_objects.fcgi" => (HttpStatusCode.OK, recovered ? MatchingDevice : UnreadableDevice),
                "/create_objects.fcgi" => (HttpStatusCode.OK, """{"ids":["\uD800"]}"""),
                "/get_configuration.fcgi" => (HttpStatusCode.OK, """{"online_client":{"server_id":72}}"""),
                _ => (HttpStatusCode.OK, "{}")
            }
        };
        var controller = Create(db, handler);
        var model = new OperationModesViewModel
        {
            ConfirmOnlinePrerequisites = true,
            ReuseExistingDevice = false,
            ExistingDeviceId = 19,
            ServerName = "hub",
            ServerUrl = "https://hub.invalid"
        };
        controller.ModelState.SetModelValue(nameof(model.ExistingDeviceId), "19", "19");
        controller.ModelState.SetModelValue(nameof(model.ReuseExistingDevice), "false", "false");
        controller.ModelState.SetModelValue(nameof(model.ConfirmOnlinePrerequisites), "true", "true");

        var result = await controller.ApplyEnterprise(model);

        Assert.Same(model, Assert.IsType<ViewResult>(result).Model);
        string[] expected = initiallyAbsent
            ? ["/load_objects.fcgi", "/create_objects.fcgi", "/load_objects.fcgi"]
            : ["/load_objects.fcgi"];
        Assert.Equal(expected, handler.Requests.Select(r => new Uri(r.Url).AbsolutePath)
            .Where(path => path is not ("/get_configuration.fcgi" or "/session_is_valid.fcgi" or "/system_information.fcgi")));
        Assert.Equal(72L, model.CurrentServerId);
        Assert.Equal(candidate, model.ExistingDeviceId);
        Assert.True(model.ReuseExistingDevice);
        Assert.False(model.ConfirmOnlinePrerequisites);
        Assert.Empty(controller.ModelState);
        Assert.Contains(recovered ? "ID 31" : "Não repita a criação", model.ReconciliationMessage);
        Assert.Empty(model.ResultMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Index_UnreadableField_DoesNotDiscardIndependentReadings(bool brokenConfiguration)
    {
        using var db = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler
        {
            Respond = request => new Uri(request.Url).AbsolutePath switch
            {
                "/get_configuration.fcgi" => (HttpStatusCode.OK, brokenConfiguration
                    ? """{"general":{"online":"\uD800","local_identification":1}}"""
                    : """{"general":{"online":1,"local_identification":1}}"""),
                "/session_is_valid.fcgi" => (HttpStatusCode.OK, brokenConfiguration
                    ? """{"session_is_valid":true}"""
                    : """{"session_is_valid":"\uD800"}"""),
                "/system_information.fcgi" => (HttpStatusCode.OK, """{"product_name":"Fixture"}"""),
                _ => (HttpStatusCode.NotFound, "{}")
            }
        };

        var result = await Create(db, handler).Index();

        var model = Assert.IsType<OperationModesViewModel>(Assert.IsType<ViewResult>(result).Model);
        Assert.Equal("Fixture", model.DetectedProductModel);
        Assert.Equal(brokenConfiguration, model.SessionValidated);
        if (brokenConfiguration)
        {
            Assert.Equal("unknown", model.CurrentModeKey);
            Assert.DoesNotContain(model.Profiles, profile => profile.IsCurrent);
        }
        else
        {
            Assert.Contains("Não foi possível validar", model.SessionStatusSummary);
            Assert.Equal("pro", Assert.Single(model.Profiles, profile => profile.IsCurrent).Key);
        }
    }

    private static OperationModesController Create(SqliteTestDatabase db, RecordingHttpMessageHandler handler)
    {
        const string address = "http://device.local";
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Features.Set<ISessionFeature>(new TestSessionFeature());
        context.Session.SetString("ControlID_DeviceAddress", address);
        var api = OfficialApiTestFactory.Create(context, handler);
        api.SetDeviceSession(address, Guid.NewGuid().ToString("N"));
        return new OperationModesController(api, new(), new(), new(),
            new MonitorEventRepository(db.Context, NullLogger<MonitorEventRepository>.Instance),
            NullLogger<OperationModesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }
}
