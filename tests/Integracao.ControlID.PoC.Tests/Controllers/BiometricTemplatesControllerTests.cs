using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.BiometricTemplates;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class BiometricTemplatesControllerTests
{
    private const string SingleTemplate = """
        {"templates":[{"id":42,"user_id":7,"template":"synthetic","type":0,
            "finger_position":3,"finger_type":1,"begin_time":3600,"end_time":null}]}
        """;
    private const string Rejection = """{"error":"fixture-private-detail"}""";
    private readonly RecordingHttpMessageHandler _handler = new();

    [Theory]
    [InlineData(HttpStatusCode.Accepted, "application/json")]
    [InlineData(HttpStatusCode.OK, "application/octet-stream")]
    public async Task Valid_array_requires_completed_nonbinary_response(HttpStatusCode status, string mime)
    {
        _handler.EnqueueResponse(new HttpResponseMessage(status)
        {
            Content = new StringContent(SingleTemplate, System.Text.Encoding.UTF8, mime)
        });
        var model = ViewModel<BiometricTemplateListViewModel>(await CreateController().Index());
        Assert.Empty(model.Templates);
        Assert.StartsWith("Erro ao consultar", model.ErrorMessage);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Lookahead_is_validated_before_trimming(bool duplicate, bool metadataFirst)
    {
        var controller = CreateController();
        controller.Request.Method = "GET";
        var ids = Enumerable.Range(1, 100).Append(duplicate ? 1 : 101);
        var templates = ids.Select(id => new { id });
        var metadata = Array.Empty<string>();
        _handler.EnqueueJson(metadataFirst
            ? JsonSerializer.Serialize(new { metadata, templates })
            : JsonSerializer.Serialize(new { templates, metadata }));
        var model = ViewModel<BiometricTemplateListViewModel>(await controller.Index());
        Assert.Equal(duplicate ? 0 : 100, model.Templates.Count);
        Assert.Equal(duplicate, model.ErrorMessage.StartsWith("Erro ao consultar", StringComparison.Ordinal));
        var next = controller.HttpContext.Items[Integracao.ControlID.PoC.Services.ControlIDApi.OfficialObjectPaging.HasNextPageItemKey];
        if (duplicate)
            Assert.Null(next);
        else
            Assert.True(Assert.IsType<bool>(next));
    }

    [Fact]
    public async Task Index_OrdersByUserThenIdAndMapsAlternateFieldNames()
    {
        _handler.EnqueueJson("""
            {"templates":[
                {"id":1,"user_id":9,"template":"private-marker"},
                {"id":43,"user_id":7},
                {"id":"42","userId":"7","fingerPosition":"3","fingerType":"1","endTime":"7200"}
            ]}
            """);

        var model = ViewModel<BiometricTemplateListViewModel>(await CreateController().Index());

        Assert.Empty(model.ErrorMessage);
        Assert.Equal(new long[] { 42, 43, 1 }, model.Templates.Select(item => item.Id));
        Assert.All(model.Templates, item => Assert.True(string.IsNullOrEmpty(item.Template)));
        var first = model.Templates[0];
        Assert.Equal(7, first.UserId);
        Assert.Equal(3, first.FingerPosition);
        Assert.Equal(1, first.FingerType);
        Assert.Equal(DateTime.UnixEpoch.AddHours(2).ToLocalTime(), first.EndTime);
        AssertRequest("/load_objects.fcgi");
    }

    [Fact]
    public async Task Index_DistinguishesEmptyListFromDeviceFailure()
    {
        _handler.EnqueueJson("""{"templates":[]}""");
        _handler.EnqueueJson(Rejection, HttpStatusCode.Forbidden);
        var controller = CreateController();

        var empty = ViewModel<BiometricTemplateListViewModel>(await controller.Index());
        var failed = ViewModel<BiometricTemplateListViewModel>(await controller.Index());

        Assert.Empty(empty.Templates);
        Assert.Empty(empty.ErrorMessage);
        Assert.Empty(failed.Templates);
        Assert.StartsWith("Erro ao consultar", failed.ErrorMessage);
        Assert.DoesNotContain("fixture-private-detail", failed.ErrorMessage);
    }

    [Fact]
    public async Task Details_LoadsOnlyRequestedTemplateAndConvertsUnixTime()
    {
        _handler.EnqueueJson(SingleTemplate);

        var model = ViewModel<BiometricTemplateViewModel>(await CreateController().Details(42));

        AssertRequest("/load_objects.fcgi", 42);
        Assert.Equal(42, model.Id);
        Assert.Equal(7, model.UserId);
        Assert.Equal("synthetic", model.Template);
        Assert.Equal(DateTime.UnixEpoch.AddHours(1).ToLocalTime(), model.BeginTime);
        Assert.Null(model.EndTime);
    }

    [Fact]
    public async Task Edit_PopulatesFormFromRequestedTemplate()
    {
        _handler.EnqueueJson(SingleTemplate);

        var model = ViewModel<BiometricTemplateEditViewModel>(await CreateController().Edit(42));

        AssertRequest("/load_objects.fcgi", 42);
        Assert.Equal(42L, model.Id);
        Assert.Equal(7, model.UserId);
        Assert.Equal("synthetic", model.Template);
        Assert.Equal(3, model.FingerPosition);
        Assert.Equal(1, model.FingerType);
    }

    [Fact]
    public async Task Delete_LoadsConfirmationWithoutDestroyingTemplate()
    {
        _handler.EnqueueJson(SingleTemplate);

        var model = ViewModel<BiometricTemplateDeleteViewModel>(await CreateController().Delete(42));

        AssertRequest("/load_objects.fcgi", 42);
        Assert.Equal(42, model.Id);
        Assert.Equal(7, model.UserId);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"templates":[]}""")]
    [InlineData(HttpStatusCode.OK, """{"templates":[{"id":42},{"id":"42"}]}""")]
    [InlineData(HttpStatusCode.OK, """{"templates":[{"id":42},false]}""")]
    [InlineData(HttpStatusCode.OK, """{"templates":[{"id":43,"user_id":7}]}""")]
    [InlineData(HttpStatusCode.Forbidden, Rejection)]
    public async Task MissingOrRejectedTemplate_ReturnsNotFoundWithoutMutation(HttpStatusCode status, string response)
    {
        _handler.Respond = _ => (status, response);
        var controller = CreateController();

        Assert.IsType<NotFoundResult>(await controller.Details(42));
        Assert.IsType<NotFoundResult>(await controller.Edit(42));
        Assert.IsType<NotFoundResult>(await controller.Delete(42));
        Assert.Equal(3, _handler.Requests.Count);
        Assert.All(_handler.Requests, request =>
        {
            Assert.Equal("/load_objects.fcgi", new Uri(request.Url).AbsolutePath);
            using var body = JsonDocument.Parse(request.Body);
            Assert.Equal(42, body.RootElement.GetProperty("where").GetProperty("templates").GetProperty("id").GetInt64());
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Save_SendsExpectedValuesAndScopesOnlyUpdates(bool editing)
    {
        var controller = CreateController();
        var model = Form(editing);
        _handler.EnqueueJson(editing ? """{"changes":1}""" : """{"ids":[42]}""");

        var result = editing ? await controller.Edit(42, model) : await controller.Create(model);

        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("success", controller.TempData["StatusType"]);
        var payload = editing
            ? AssertRequest("/modify_objects.fcgi", 42)
            : AssertRequest("/create_objects.fcgi");
        var values = payload.GetProperty("values");
        var item = editing ? values : Assert.Single(values.EnumerateArray());
        Assert.False(item.TryGetProperty("id", out _));
        Assert.Equal(7, item.GetProperty("user_id").GetInt64());
        Assert.Equal("synthetic", item.GetProperty("template").GetString());
        Assert.Equal(0, item.GetProperty("type").GetInt32());
        Assert.Equal(3, item.GetProperty("finger_position").GetInt32());
        Assert.Equal(1, item.GetProperty("finger_type").GetInt32());
        Assert.Equal(3600, item.GetProperty("begin_time").GetInt64());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("end_time").ValueKind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Save_WhenRejectedPreservesFormAndOmitsResponseBody(bool editing)
    {
        _handler.EnqueueJson(Rejection, HttpStatusCode.BadRequest);
        var controller = CreateController();
        var model = Form(editing);

        var result = editing ? await controller.Edit(42, model) : await controller.Create(model);

        Assert.Same(model, ViewModel<BiometricTemplateEditViewModel>(result));
        var error = Assert.Single(controller.ModelState[string.Empty]!.Errors);
        Assert.StartsWith(editing ? "Erro ao atualizar" : "Erro ao criar", error.ErrorMessage);
        Assert.DoesNotContain("fixture-private-detail", error.ErrorMessage);
        Assert.Empty(controller.TempData);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task InvalidFormOrMismatchedId_NeverSendsChanges()
    {
        var controller = CreateController();
        var model = Form(editing: true);
        Assert.IsType<NotFoundResult>(await controller.Edit(43, model));

        model.Template = string.Empty;
        controller.ModelState.AddModelError(nameof(model.Template), "Required");
        Assert.Same(model, ViewModel<BiometricTemplateEditViewModel>(await controller.Edit(42, model)));
        model.Id = null;
        Assert.Same(model, ViewModel<BiometricTemplateEditViewModel>(await controller.Create(model)));
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "success")]
    [InlineData(HttpStatusCode.Forbidden, "danger")]
    public async Task DeleteConfirmed_TargetsOnlyRequestedIdAndReportsOutcome(HttpStatusCode status, string expected)
    {
        _handler.EnqueueJson(status == HttpStatusCode.OK ? """{"changes":1}""" : Rejection, status);
        var controller = CreateController();

        var result = await controller.DeleteConfirmed(42);

        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
        var payload = AssertRequest("/destroy_objects.fcgi", 42);
        Assert.False(payload.TryGetProperty("values", out _));
        Assert.Equal(expected, controller.TempData["StatusType"]);
        Assert.DoesNotContain("fixture-private-detail", Assert.IsType<string>(controller.TempData["StatusMessage"]));
    }

    [Fact]
    public async Task Disconnected_ReportsMissingSessionWithoutSendingRequests()
    {
        var controller = CreateController(connected: false);
        var list = ViewModel<BiometricTemplateListViewModel>(await controller.Index());
        Assert.Contains("conectar", list.ErrorMessage);
        Assert.IsType<NotFoundResult>(await controller.Details(42));

        var model = Form(editing: false);
        Assert.Same(model, ViewModel<BiometricTemplateEditViewModel>(await controller.Create(model)));
        Assert.Contains("conectar", Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage);
        Assert.IsType<RedirectToActionResult>(await controller.DeleteConfirmed(42));
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Empty(_handler.Requests);
    }

    private JsonElement AssertRequest(string path, long? id = null)
    {
        var request = Assert.Single(_handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(path, new Uri(request.Url).AbsolutePath);
        var payload = JsonSerializer.Deserialize<JsonElement>(request.BodyBytes);
        Assert.Equal("templates", payload.GetProperty("object").GetString());
        if (id.HasValue)
            Assert.Equal(id.Value, payload.GetProperty("where").GetProperty("templates").GetProperty("id").GetInt64());
        else
            Assert.False(payload.TryGetProperty("where", out _));
        return payload;
    }

    private static T ViewModel<T>(IActionResult result) =>
        Assert.IsType<T>(Assert.IsType<ViewResult>(result).Model);

    private static BiometricTemplateEditViewModel Form(bool editing) => new()
    {
        Id = editing ? 42 : null,
        UserId = 7,
        Template = "synthetic",
        Type = 0,
        FingerPosition = 3,
        FingerType = 1,
        BeginTime = DateTime.UnixEpoch.AddHours(1)
    };

    private BiometricTemplatesController CreateController(bool connected = true)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<ISessionFeature>(new TestSessionFeature());
        var api = OfficialApiTestFactory.Create(context, _handler);
        if (connected)
        {
            context.Session.SetString("ControlID_DeviceAddress", "http://device.local");
            api.SetDeviceSession("http://device.local", "fixture-session");
        }

        return new BiometricTemplatesController(api, NullLogger<BiometricTemplatesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            TempData = new TempDataDictionary(context, new DictionaryTempDataProvider())
        };
    }
}
