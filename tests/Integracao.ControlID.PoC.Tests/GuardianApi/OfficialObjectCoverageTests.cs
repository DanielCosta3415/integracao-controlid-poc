using System.Net;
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

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class OfficialObjectCoverageTests
{
    private readonly RecordingHttpMessageHandler _handler = new();

    [Fact]
    public async Task Missing_selection_does_not_default_to_areas_on_write()
    {
        var model = new OfficialObjectsViewModel { CreateValuesJson = """[{"name":"fixture"}]""" };
        await Controller().Create(model);
        Assert.Contains("Selecione", model.ErrorMessage);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task Every_catalog_example_has_a_matching_filter_and_valid_values()
    {
        var controller = Controller();
        var catalog = Assert.IsType<OfficialObjectsViewModel>(Assert.IsType<ViewResult>(controller.Index(null)).Model);
        Assert.NotEmpty(catalog.Definitions);
        foreach (var definition in catalog.Definitions)
        {
            var model = new OfficialObjectsViewModel { SelectedObjectName = definition.Name };
            controller.SelectObject(model);
            foreach (var section in new[] { "create", "modify" })
            {
                _handler.EnqueueJson("{}");
                await Submit(controller, section, model);
                Assert.True(model.ResultStatusType == "success", $"{definition.Name}/{section}: {model.ErrorMessage}");
            }
        }
    }

    [Theory]
    [InlineData("create")]
    [InlineData("upsert")]
    [InlineData("modify")]
    [InlineData("destroy")]
    public async Task Write_never_substitutes_examples_for_blank_fields_or_unknown_objects(string section)
    {
        var controller = Controller();
        var blank = Input();
        blank.CreateValuesJson = blank.UpsertValuesJson = blank.ModifyValuesJson = blank.DestroyWhereJson = " ";
        var unknown = Input();
        unknown.SelectedObjectName = "unknown";
        foreach (var model in new[] { blank, unknown })
        {
            model.ResponseJson = "previous";
            AssertSection(await Submit(controller, section, model), model, section);
            Assert.NotEmpty(model.ErrorMessage);
            Assert.Empty(model.ResponseJson);
            Assert.Empty(_handler.Requests);
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("[{}]")]
    [InlineData("[null]")]
    public async Task Empty_or_invalid_values_never_reach_the_device(string values)
    {
        foreach (var section in new[] { "create", "upsert", "modify" })
        {
            var model = Input();
            model.CreateValuesJson = model.UpsertValuesJson = model.ModifyValuesJson = values;
            AssertSection(await Submit(Controller(), section, model), model, section);
            Assert.NotEmpty(model.ErrorMessage);
            Assert.Empty(_handler.Requests);
        }
    }

    [Theory]
    [InlineData("""{"areas":{"id":{}}}""")]
    [InlineData("""{"areas":{"id":{"=":null}}}""")]
    [InlineData("""{"areas":{"id":1,"id":2}}""")]
    [InlineData("""{"areas":{" ":1}}""")]
    [InlineData("""{"areas":{"id":[]}}""")]
    [InlineData("""{"areas":{"id":[null]}}""")]
    [InlineData("""{"areas":{"id":[{}]}}""")]
    [InlineData("""{"areas":{"id":[1,[2,[]]]}}""")]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"areas":null}""")]
    [InlineData("""{"areas":{"id":1},"areas":{"id":2}}""")]
    [InlineData("""{"areas":{}}""")]
    [InlineData("""{"groups":{"id":44}}""")]
    public async Task Writes_reject_missing_or_unrelated_filters_even_after_confirmation(string filter)
    {
        foreach (var section in new[] { "modify", "destroy" })
        {
            var model = Input();
            model.ModifyWhereJson = model.DestroyWhereJson = filter;
            AssertSection(await Submit(Controller(), section, model), model, section);
            Assert.NotEmpty(model.ErrorMessage);
            Assert.Empty(_handler.Requests);
        }
    }

    [Theory]
    [InlineData(null, "areas")]
    [InlineData("unknown", "areas")]
    [InlineData("GROUPS", "groups")]
    public void Index_SelectsCanonicalDefinitionAndLoadsSamples(string? requested, string expected)
    {
        var view = Assert.IsType<ViewResult>(Controller().Index(requested));
        var model = Assert.IsType<OfficialObjectsViewModel>(view.Model);

        Assert.Equal(expected, model.SelectedObjectName);
        Assert.Equal("info", model.ResultStatusType);
        Assert.Contains(model.Definitions, item => item.Name == "users");
        using var filter = JsonDocument.Parse(model.LoadWhereJson);
        Assert.True(filter.RootElement.GetProperty(expected).GetProperty("id").GetInt64() > 0);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public void SelectObject_OperatorResetsAllPostedSamplesToAreas()
    {
        var model = Input();
        model.SelectedObjectName = "groups";

        var result = Controller(AppSecurityRoles.Operator).SelectObject(model);

        AssertSection(result, model, "catalog");
        var area = Assert.Single(model.Definitions);
        Assert.Equal("areas", area.Name);
        Assert.Equal("areas", model.SelectedObjectName);
        Assert.Equal(area.CreateSampleJson, model.CreateValuesJson);
        Assert.Equal(area.CreateSampleJson, model.UpsertValuesJson);
        Assert.Equal(area.LoadWhereSampleJson, model.LoadWhereJson);
        Assert.Equal(area.ModifyWhereSampleJson, model.ModifyWhereJson);
        Assert.Equal(area.ModifyValuesSampleJson, model.ModifyValuesJson);
        Assert.Equal(area.ModifyWhereSampleJson, model.DestroyWhereJson);
        Assert.Equal("info", model.ResultStatusType);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("index")]
    [InlineData("catalog")]
    [InlineData("load")]
    [InlineData("create")]
    [InlineData("upsert")]
    [InlineData("modify")]
    [InlineData("destroy")]
    public async Task Disconnected_ShowsConnectionErrorWithoutSending(string section)
    {
        var controller = Controller(connected: false);
        var result = section == "index" ? controller.Index() : await Submit(controller, section, Input());
        var model = Assert.IsType<OfficialObjectsViewModel>(Assert.IsType<ViewResult>(result).Model);

        Assert.Contains("conectar-se", model.ErrorMessage);
        Assert.Empty(model.ResultMessage);
        Assert.Empty(model.ResponseJson);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("create", "/create_objects.fcgi", """{"object":"areas","values":[{"id":41,"name":"Hall"}]}""", """{"ids":[41]}""")]
    [InlineData("upsert", "/create_or_modify_objects.fcgi", """{"object":"areas","values":[{"id":42,"name":"Lab"}]}""", """{"ids":[42]}""")]
    [InlineData("modify", "/modify_objects.fcgi", """{"object":"areas","where":{"areas":{"id":43}},"values":{"name":"Annex"}}""", """{"changes":1}""")]
    [InlineData("destroy", "/destroy_objects.fcgi", """{"object":"areas","where":{"areas":{"id":44}}}""", """{"changes":1}""")]
    public async Task Administrator_SendsOnlySelectedOperationFields(string section, string path, string expected, string response)
    {
        _handler.EnqueueJson(response);
        var model = Input();

        AssertSection(await Submit(Controller(), section, model), model, section);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(path, new Uri(request.Url).AbsolutePath);
        Assert.Equal("application/json", request.ContentType);
        AssertJson(expected, request.Body);
        Assert.Equal("success", model.ResultStatusType);
        Assert.Empty(model.ErrorMessage);
        AssertJson(response, model.ResponseJson);
    }

    [Theory]
    [InlineData("load", "Erro ao carregar objetos")]
    [InlineData("create", "Erro ao criar objetos")]
    [InlineData("upsert", "Erro ao executar create-or-modify")]
    [InlineData("modify", "Erro ao modificar objetos")]
    [InlineData("destroy", "Erro ao remover objetos")]
    public async Task DeviceConflict_ShowsOperationAndStatusButNotBody(string section, string message)
    {
        _handler.EnqueueJson("""{"error":"internal-device-detail"}""", HttpStatusCode.Conflict);
        var model = Input();

        AssertSection(await Submit(Controller(), section, model), model, section);

        Assert.Single(_handler.Requests);
        Assert.Contains(message, model.ErrorMessage);
        Assert.Contains("HTTP 409", model.ErrorMessage);
        Assert.DoesNotContain("internal-device-detail", model.ErrorMessage);
        Assert.Empty(model.ResponseJson);
        Assert.Empty(model.ResultMessage);
        Assert.NotEqual("success", model.ResultStatusType);
    }

    [Fact]
    public async Task Modify_EmptyErrorBodyReportsStatusWithoutBodyNotice()
    {
        _handler.EnqueueJson("", HttpStatusCode.BadRequest);
        var model = Input();

        await Controller().Modify(model);

        Assert.Single(_handler.Requests);
        Assert.Contains("(status HTTP 400).", model.ErrorMessage);
        Assert.Empty(model.ResponseJson);
    }

    [Fact]
    public async Task Create_TransportFailureDoesNotExposeException()
    {
        _handler.Respond = _ => throw new HttpRequestException("private-transport-detail");
        var model = Input();

        await Controller().Create(model);

        Assert.Single(_handler.Requests);
        Assert.Contains("Erro ao criar objetos:", model.ErrorMessage);
        Assert.DoesNotContain("private-transport-detail", model.ErrorMessage);
        Assert.Empty(model.ResponseJson);
    }

    [Fact]
    public async Task Administrator_NonJsonSuccessPreservesRawResponse()
    {
        _handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("OK") });
        var model = Input();

        await Controller().CreateOrModify(model);

        Assert.Single(_handler.Requests);
        Assert.Equal("success", model.ResultStatusType);
        Assert.Equal("OK", model.ResponseJson);
    }

    [Fact]
    public async Task Load_WithoutRecognizedRoleForbidsEvenAreas()
    {
        Assert.IsType<ForbidResult>(await Controller("Unassigned").Load(Input()));
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"groups":{"id":45}}""")]
    [InlineData("""{"areas":null}""")]
    [InlineData("""{"areas":{}}""")]
    [InlineData("""{"areas":{"id":"45"}}""")]
    [InlineData("""{"areas":{"id":45.5}}""")]
    [InlineData("""{"areas":{"id":9223372036854775808}}""")]
    [InlineData("""{"areas":{"id":45},"groups":{}}""")]
    [InlineData("""{"areas":{"id":45,"name":"Hall"}}""")]
    [InlineData("""{"areas":{"id":45,"id":46}}""")]
    public async Task Operator_RejectsFiltersOtherThanSingleIntegerId(string filter)
    {
        var model = Input();
        model.LoadWhereJson = filter;
        model.ResponseJson = "previous";

        AssertSection(await Controller(AppSecurityRoles.Operator).Load(model), model, "load");

        Assert.Contains("filtro por ID", model.ErrorMessage);
        Assert.Empty(model.ResponseJson);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("""{"groups":[]}""")]
    [InlineData("""{"areas":{}}""")]
    [InlineData("""{"areas":[{"id":45,"name":"Hall"},{"id":46}]}""")]
    public async Task Operator_InvalidDeviceResponseLeavesNoPartialOrStaleData(string response)
    {
        _handler.EnqueueJson(response);
        var model = Input();
        model.ResponseJson = "previous";

        AssertSection(await Controller(AppSecurityRoles.Operator).Load(model), model, "load");

        AssertJson("""{"object":"areas","fields":["id","name"],"where":{"areas":{"id":45}}}""",
            Assert.Single(_handler.Requests).Body);
        Assert.NotEmpty(model.ErrorMessage);
        Assert.Empty(model.ResponseJson);
        Assert.Empty(model.ResultMessage);
    }

    [Fact]
    public async Task Modify_rejects_array_values_but_accepts_a_nonempty_comparison()
    {
        var model = Input();
        var controller = Controller();
        model.ModifyWhereJson = """{"areas":{"id":{">":5}}}""";
        model.ModifyValuesJson = """[{"name":"fixture"}]""";
        await controller.Modify(model);
        Assert.NotEmpty(model.ErrorMessage);
        Assert.Empty(_handler.Requests);

        model.ModifyValuesJson = """{"name":"fixture"}""";
        _handler.EnqueueJson("""{"changes":1}""");
        await controller.Modify(model);
        Assert.Empty(model.ErrorMessage);
        AssertJson("""{"object":"areas","where":{"areas":{"id":{">":5}}},"values":{"name":"fixture"}}""",
            Assert.Single(_handler.Requests).Body);
    }

    private static OfficialObjectsViewModel Input() => new()
    {
        SelectedObjectName = "AREAS",
        CreateValuesJson = """[{"id":41,"name":"Hall"}]""",
        UpsertValuesJson = """[{"id":42,"name":"Lab"}]""",
        ModifyWhereJson = """{"areas":{"id":43}}""",
        ModifyValuesJson = """{"name":"Annex"}""",
        DestroyWhereJson = """{"areas":{"id":44}}""",
        DestroyConfirmationPhrase = HighImpactOperationGuard.BuildDestroyObjectsConfirmation("areas"),
        LoadWhereJson = """{"areas":{"id":45}}"""
    };

    private static Task<IActionResult> Submit(OfficialObjectsController controller, string section, OfficialObjectsViewModel model)
        => section switch
        {
            "catalog" => Task.FromResult(controller.SelectObject(model)),
            "load" => controller.Load(model),
            "create" => controller.Create(model),
            "upsert" => controller.CreateOrModify(model),
            "modify" => controller.Modify(model),
            "destroy" => controller.Destroy(model),
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };

    private static void AssertSection(IActionResult result, OfficialObjectsViewModel model, string section)
    {
        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.Same(model, view.Model);
        Assert.Equal(section, model.ActiveSection);
    }

    private static void AssertJson(string expected, string actual)
    {
        using var contract = JsonDocument.Parse(expected);
        using var received = JsonDocument.Parse(actual);
        Assert.True(JsonElement.DeepEquals(contract.RootElement, received.RootElement), actual);
    }

    private OfficialObjectsController Controller(string role = AppSecurityRoles.Administrator, bool connected = true)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "fixture"))
        };
        context.Features.Set<ISessionFeature>(new TestSessionFeature());
        var api = OfficialApiTestFactory.Create(context, _handler);
        if (connected)
        {
            context.Session.SetString("ControlID_DeviceAddress", "http://device.local");
            api.SetDeviceSession("http://device.local", "fixture-session");
        }

        return new OfficialObjectsController(api, NullLogger<OfficialObjectsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            TempData = new TempDataDictionary(context, new DictionaryTempDataProvider())
        };
    }
}
