using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Tests.GuardianApi;
using Integracao.ControlID.PoC.ViewModels.BiometricTemplates;
using Integracao.ControlID.PoC.ViewModels.DocumentedFeatures;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class FeatureJourneyTests
{
    [Theory]
    [InlineData(true, """{"active":false,"cause":4}""")]
    [InlineData(false, """{"active":null,"cause":4}""")]
    public async Task Index_WhenCombinedReadIsEmpty_UsesSectionReadsAndIndependentAlarmStatus(
        bool sectionsAvailable, string alarmStatus)
    {
        var scenario = new DeviceScenario();
        var controller = scenario.Attach(new DocumentedFeaturesController(scenario.Api, new(new()), new(), new(),
            NullLogger<DocumentedFeaturesController>.Instance));
        scenario.Handler.Respond = request => (HttpStatusCode.OK, new Uri(request.Url).AbsolutePath switch
        {
            "/alarm_status.fcgi" => alarmStatus,
            "/system_information.fcgi" => """{"idcloud_code":"fixture-code"}""",
            "/get_configuration.fcgi" when sectionsAvailable => SectionResponse(request.Body),
            _ => string.Empty
        });

        var model = DeviceScenario.Model<DocumentedFeaturesViewModel>(await controller.Index());

        Assert.Equal(sectionsAvailable, model.AttendanceCustomLogTypesEnabled);
        Assert.Equal(sectionsAvailable ? 81L : (long?)null, model.OnlineExistingDeviceId);
        Assert.Equal(sectionsAvailable, model.SecuritySnmpEnabled);
        Assert.Equal(sectionsAvailable, model.VisitorsCollectCardOnExit);
        Assert.Equal(sectionsAvailable, model.AlarmDeviceViolationEnabled);
        Assert.False(model.AlarmActive);
        Assert.Equal(4, model.AlarmCause);
        Assert.Equal("fixture-code", model.IdCloudVerificationCode);
        Assert.Equal(7, scenario.Handler.Requests.Count(r => new Uri(r.Url).AbsolutePath == "/get_configuration.fcgi"));
    }

    private static string SectionResponse(string body)
    {
        using var document = JsonDocument.Parse(body);
        var request = document.RootElement;
        if (request.TryGetProperty("identifier", out _) && request.TryGetProperty("online_client", out _))
            return string.Empty;
        if (request.TryGetProperty("identifier", out _))
            return """{"identifier":{"log_type":"1"}}""";
        if (request.TryGetProperty("online_client", out _))
            return """{"online_client":{"server_id":"81"}}""";
        if (request.TryGetProperty("snmp_agent", out _))
            return """{"snmp_agent":{"snmp_enabled":true}}""";
        if (request.TryGetProperty("sec_box", out _))
            return """{"sec_box":{"catra_collect_visitor_card":1}}""";
        if (request.TryGetProperty("alarm", out _))
            return """{"alarm":{"device_violation_enabled":"true"}}""";
        return "{}";
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, 42L)]
    public async Task TemplateForms_RequireIdAndConnectionOnlyForExistingRecords(bool connected, long? id)
    {
        var scenario = new DeviceScenario(connected);
        var controller = Templates(scenario);

        var form = DeviceScenario.Model<BiometricTemplateEditViewModel>(controller.Create());
        Assert.Null(form.Id);
        Assert.IsType<NotFoundResult>(await controller.Details(id));
        Assert.IsType<NotFoundResult>(await controller.Edit(id));
        Assert.IsType<NotFoundResult>(await controller.Delete(id));
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Edit_WhenDisconnected_PreservesTemplateWithoutSendingIt()
    {
        var scenario = new DeviceScenario(connected: false);
        var controller = Templates(scenario);
        var form = new BiometricTemplateEditViewModel { Id = 42, UserId = 7, Template = "synthetic" };

        var result = await controller.Edit(42, form);

        Assert.Same(form, DeviceScenario.Model<BiometricTemplateEditViewModel>(result));
        Assert.Contains("conectar", Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{"templates":{}}""")]
    [InlineData("""{"templates":null}""")]
    [InlineData("""{"error":"private-marker","templates":[]}""")]
    [InlineData("""{"templates":[{"id":1},null]}""")]
    [InlineData("""{"templates":[{"id":1},{"id":"1"}]}""")]
    [InlineData("""{"templates":[{"id":true}]}""")]
    [InlineData("""{"templates":[{"id":1},{"template":"private-marker"}]}""")]
    [InlineData("""{"templates":[{"id":1,"id":2}]}""")]
    [InlineData("""{"templates":[],"templates":[]}""")]
    [InlineData("[]")]
    [InlineData("{")]
    public async Task Index_InvalidTemplateCollection_NeverConfirmsAbsence(string response)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(response);

        var model = DeviceScenario.Model<BiometricTemplateListViewModel>(await Templates(scenario).Index());

        Assert.Empty(model.Templates);
        Assert.StartsWith("Erro ao consultar", model.ErrorMessage);
        Assert.DoesNotContain("private-marker", model.ErrorMessage);
        Assert.Single(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Details_ParsesCreationDateAndDefaultsMalformedOptionalFields()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""
            {"templates":[{"id":42,"userId":"invalid","fingerType":"invalid",
                "beginTime":"invalid","createdAt":"2025-01-02T03:04:05"}]}
            """);

        var model = DeviceScenario.Model<BiometricTemplateViewModel>(await Templates(scenario).Details(42));

        Assert.Equal(new DateTime(2025, 1, 2, 3, 4, 5), model.CreatedAt);
        Assert.Equal(0, model.UserId);
        Assert.Equal(0, model.FingerType);
        Assert.Null(model.BeginTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_WhenStatusStorageFails_PreservesFormWithoutRepeatingWrite(bool editing)
    {
        var scenario = new DeviceScenario();
        var controller = Templates(scenario);
        controller.TempData = new TempDataDictionary(scenario.Context, new FailFirstLoadProvider());
        var form = new BiometricTemplateEditViewModel { Id = editing ? 42 : null, UserId = 7, Template = "synthetic" };

        var result = editing ? await controller.Edit(42, form) : await controller.Create(form);

        Assert.Same(form, DeviceScenario.Model<BiometricTemplateEditViewModel>(result));
        var message = Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage;
        Assert.StartsWith(editing ? "Erro ao atualizar" : "Erro ao criar", message);
        Assert.DoesNotContain("fixture-private-detail", message);
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(editing ? "/modify_objects.fcgi" : "/create_objects.fcgi", new Uri(request.Url).AbsolutePath);
    }

    [Fact]
    public async Task Delete_WhenStatusStorageFails_RedirectsWithSafeWarningWithoutRepeatingWrite()
    {
        var scenario = new DeviceScenario();
        var controller = Templates(scenario);
        controller.TempData = new TempDataDictionary(scenario.Context, new FailFirstLoadProvider());

        var result = await controller.DeleteConfirmed(42);

        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.DoesNotContain("fixture-private-detail", Assert.IsType<string>(controller.TempData["StatusMessage"]));
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/destroy_objects.fcgi", new Uri(request.Url).AbsolutePath);
    }

    private static BiometricTemplatesController Templates(DeviceScenario scenario) =>
        scenario.Attach(new BiometricTemplatesController(scenario.Api, NullLogger<BiometricTemplatesController>.Instance));

    internal sealed class FailFirstLoadProvider(Exception? failure = null) : ITempDataProvider
    {
        private bool _failed;

        public IDictionary<string, object?> LoadTempData(HttpContext context)
        {
            if (_failed)
                return new Dictionary<string, object?>();

            _failed = true;
            throw failure ?? new IOException("fixture-private-detail");
        }

        public void SaveTempData(HttpContext context, IDictionary<string, object?> values) =>
            throw new NotSupportedException();
    }
}
