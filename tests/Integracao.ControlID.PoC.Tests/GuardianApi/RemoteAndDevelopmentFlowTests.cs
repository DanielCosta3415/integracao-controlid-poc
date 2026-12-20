using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json.Nodes;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Development;
using Integracao.ControlID.PoC.ViewModels.RemoteActions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public sealed class RemoteAndDevelopmentFlowTests
{
    private static RemoteActionsController Remote(DeviceScenario device) =>
        device.Attach(new RemoteActionsController(device.Api, NullLogger<RemoteActionsController>.Instance));

    // Direct action calls do not run MVC's validation pipeline.
    private static void Validate(Controller controller, object model)
    {
        var errors = new List<ValidationResult>();
        Validator.TryValidateObject(model, new ValidationContext(model), errors, validateAllProperties: true);
        foreach (var error in errors)
        {
            foreach (var field in error.MemberNames.DefaultIfEmpty(string.Empty))
                controller.ModelState.AddModelError(field, error.ErrorMessage!);
        }
    }

    private static string AssertFlash(Controller controller, IActionResult result, string destination, string type)
    {
        Assert.Equal(destination, Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal(type, controller.TempData["StatusType"]);
        var message = Assert.IsType<string>(controller.TempData["StatusMessage"]);
        Assert.False(string.IsNullOrWhiteSpace(message));
        return message;
    }

    private static void AssertPost(DeviceScenario device, string url, string? json)
    {
        var request = Assert.Single(device.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(url, request.Url);
        if (json is null)
        {
            Assert.Empty(request.BodyBytes);
            return;
        }

        Assert.Equal("application/json", request.ContentType);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(request.Body)), request.Body);
    }

    [Fact]
    public void RemotePages_PresentCatalogMatchingDetailsAndFormDefaultsWithoutConnection()
    {
        var device = new DeviceScenario(connected: false);
        var controller = Remote(device);
        var list = DeviceScenario.Model<RemoteActionListViewModel>(controller.Index());
        string[] expected = ["activate_buzzer", "cancel_remote_enroll", "open_door", "remote_authorization", "remote_enroll", "send_message"];
        Assert.Equal(expected, list.Actions.Select(item => item.Action).Order(StringComparer.Ordinal));
        foreach (var item in list.Actions)
        {
            Assert.False(string.IsNullOrWhiteSpace(item.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(item.Parameters));
            var details = DeviceScenario.Model<RemoteActionViewModel>(controller.Details(item.Action));
            Assert.Equal(item.Action, details.Action);
            Assert.Equal(item.DisplayName, details.DisplayName);
        }

        var enroll = DeviceScenario.Model<RemoteEnrollViewModel>(controller.Enroll());
        Assert.Equal("face", enroll.Type);
        Assert.True(enroll.Save);
        Assert.True(enroll.Sync);
        var authorization = DeviceScenario.Model<RemoteAuthorizationViewModel>(controller.Authorization());
        Assert.Equal(7, authorization.Event);
        Assert.Equal(1, authorization.PortalId);
        Assert.Equal("door", authorization.ActionName);
        Assert.Equal("door=1", authorization.ActionParameters);
        Assert.Empty(device.Handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("unknown")]
    public void Details_ReturnsNotFoundForMissingOrUnknownAction(string action)
    {
        var device = new DeviceScenario();
        Assert.IsType<NotFoundResult>(Remote(device).Details(action));
        Assert.Empty(device.Handler.Requests);
    }

    [Theory]
    [InlineData("open_door", "execute_actions", """{"actions":[{"action":"door","parameters":"door=3"}]}""")]
    [InlineData("activate_buzzer", "buzzer_buzz", """{"frequency":4000,"duty_cycle":50,"timeout":1000}""")]
    [InlineData("send_message", "message_to_screen", """{"message":"Teste","timeout":3000}""")]
    [InlineData("cancel_remote_enroll", "cancel_remote_enroll", null)]
    public async Task Execute_SendsOnlyActionSpecificFieldsOnce(string action, string endpoint, string? body)
    {
        var device = new DeviceScenario();
        var controller = Remote(device);
        var result = await controller.Execute(new() { Action = action, Door = 3, Message = "Teste" });

        AssertFlash(controller, result, "Index", "success");
        AssertPost(device, $"http://device.local/{endpoint}.fcgi?session=test-session", body);
    }

    [Theory]
    [InlineData("", "Parâmetros inválidos")]
    [InlineData("open_door", "número da porta")]
    [InlineData("send_message", "mensagem")]
    [InlineData("unknown", "não suportada")]
    [InlineData("remote_enroll", "não suportada")]
    [InlineData("remote_authorization", "não suportada")]
    public async Task Execute_RejectsInvalidOrDedicatedActionsWithoutSending(string action, string reason)
    {
        var device = new DeviceScenario();
        var controller = Remote(device);
        var model = new RemoteActionExecuteViewModel { Action = action, Message = "  " };
        Validate(controller, model);
        Assert.Contains(reason, AssertFlash(controller, await controller.Execute(model), "Index", "danger"));
        Assert.Empty(device.Handler.Requests);
    }

    [Fact]
    public async Task RemotePosts_RequireConnectionEvenWithValidInputs()
    {
        var device = new DeviceScenario(connected: false);
        var controller = Remote(device);
        var result = await controller.Execute(new() { Action = "activate_buzzer" });
        Assert.Contains("autenticar", AssertFlash(controller, result, "Index", "danger"));
        var enroll = DeviceScenario.Model<RemoteEnrollViewModel>(await controller.Enroll(new() { UserId = 42 }));
        var auth = DeviceScenario.Model<RemoteAuthorizationViewModel>(
            await controller.Authorization(new() { UserId = 42, UserName = "Teste" }));
        Assert.Contains("autenticar", enroll.ErrorMessage);
        Assert.Contains("autenticar", auth.ErrorMessage);
        Assert.Empty(device.Handler.Requests);
    }

    [Fact]
    public async Task InvalidRemoteForms_PreserveInputsAndFieldErrorsWithoutSending()
    {
        var device = new DeviceScenario();
        var controller = Remote(device);
        var enroll = new RemoteEnrollViewModel { Type = " ", UserId = 42 };
        Validate(controller, enroll);
        Assert.Same(enroll, DeviceScenario.Model<RemoteEnrollViewModel>(await controller.Enroll(enroll)));
        Assert.NotEmpty(controller.ModelState["Type"]!.Errors);
        Assert.Empty(enroll.ResultStatusType);

        controller = Remote(device);
        var auth = new RemoteAuthorizationViewModel
        {
            Event = 0,
            PortalId = -1,
            UserId = 0,
            UserName = " ",
            ActionName = "",
            ActionParameters = ""
        };
        Validate(controller, auth);
        Assert.Same(auth, DeviceScenario.Model<RemoteAuthorizationViewModel>(await controller.Authorization(auth)));
        foreach (var field in new[] { "Event", "PortalId", "UserId", "UserName", "ActionName", "ActionParameters" })
            Assert.NotEmpty(controller.ModelState[field]!.Errors);
        Assert.Empty(auth.ResultStatusType);
        Assert.Empty(device.Handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"accepted":true}""")]
    [InlineData(HttpStatusCode.NoContent, "")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"internal-marker"}""")]
    public async Task Enroll_ReportsInitiationOrSafeFailure(HttpStatusCode status, string body)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(body, status);
        var result = await Remote(device).Enroll(new() { Type = "card", UserId = 42, Save = false, Sync = true });
        var model = DeviceScenario.Model<RemoteEnrollViewModel>(result);
        AssertPost(device, "http://device.local/remote_enroll.fcgi?session=test-session",
            """{"type":"card","user_id":42,"save":false,"sync":true}""");
        if (status == HttpStatusCode.BadRequest)
        {
            Assert.Equal("danger", model.ResultStatusType);
            Assert.Contains("Erro ao iniciar cadastro", model.ResultMessage);
            Assert.DoesNotContain("internal-marker", model.ResultMessage);
            Assert.Empty(model.ResponseJson);
            return;
        }

        Assert.Equal("success", model.ResultStatusType);
        Assert.Contains("callbacks", model.ResultMessage);
        Assert.Equal(status == HttpStatusCode.NoContent ? "Operação iniciada sem corpo de resposta." : body, model.ResponseJson);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"accepted":true}""")]
    [InlineData(HttpStatusCode.NoContent, "")]
    [InlineData(HttpStatusCode.Forbidden, """{"error":"internal-marker"}""")]
    public async Task Authorization_MapsPortalUserAndActionAndPresentsOutcome(HttpStatusCode status, string body)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(body, status);
        var result = await Remote(device).Authorization(new()
        {
            Event = 8,
            UserId = 42,
            UserName = "Teste",
            UserImage = true,
            PortalId = 2,
            ActionName = "door",
            ActionParameters = "door=3"
        });
        var model = DeviceScenario.Model<RemoteAuthorizationViewModel>(result);
        AssertPost(device, "http://device.local/remote_user_authorization.fcgi?session=test-session",
            """
            {"event":8,"user_id":42,"user_name":"Teste","user_image":true,"portal_id":2,
             "actions":[{"action":"door","parameters":"door=3"}]}
            """);
        if (status == HttpStatusCode.Forbidden)
        {
            Assert.Equal("danger", model.ResultStatusType);
            Assert.Contains("Erro ao executar autorização", model.ResultMessage);
            Assert.DoesNotContain("internal-marker", model.ResultMessage);
            Assert.Empty(model.ResponseJson);
            return;
        }

        Assert.Equal("success", model.ResultStatusType);
        Assert.Contains("enviada", model.ResultMessage);
        Assert.Equal(status == HttpStatusCode.NoContent ? "Operação concluída sem corpo de resposta." : body, model.ResponseJson);
    }

    [Theory]
    [InlineData("open_door")]
    [InlineData("activate_buzzer")]
    public async Task Execute_TransportFailureDoesNotRetryOrDisplayDiagnostics(string action)
    {
        var device = new DeviceScenario();
        device.Handler.Respond = _ => throw new HttpRequestException("internal-marker");
        var controller = Remote(device);
        var result = await controller.Execute(new() { Action = action, Door = 3 });
        var message = AssertFlash(controller, result, "Index", "danger");
        Assert.Contains("Erro ao executar ação remota", message);
        Assert.Equal(action == "open_door", message.Contains("Confira a porta", StringComparison.Ordinal));
        Assert.DoesNotContain("internal-marker", message);
        Assert.Single(device.Handler.Requests);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"actions":{}}""")]
    public async Task Allowed_door_response_cannot_confirm_a_missing_action_list(string body)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""{"actions":[{"action":"door","status":"allowed"}]}""");
        var result = await device.Api.InvokeAsync("execute-actions",
            System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(body),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal(body, Assert.Single(device.Handler.Requests).Body);
    }

    [Theory]
    [InlineData("""[{"action":"door","status":"allowed"}]""", false)]
    [InlineData("""[{"action":"door","status":"allowed"},{"action":"sec_box","status":"denied"}]""", false)]
    [InlineData("""[{"action":"door","status":"allowed"},{"action":"sec_box","status":"allowed"}]""", true)]
    public async Task Interlock_must_account_for_every_requested_action(string actions, bool expected)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("{\"actions\":" + actions + "}");
        var result = await device.Api.InvokeAsync("execute-actions", new
        {
            actions = new[] { new { action = "door", parameters = "door=1" }, new { action = "sec_box", parameters = "id=1" } }
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.Success);
        Assert.Single(device.Handler.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Execute_rejects_nonpositive_door_before_dispatch(int door)
    {
        var device = new DeviceScenario();
        var controller = Remote(device);
        var result = await controller.Execute(new() { Action = "open_door", Door = door });
        Assert.Contains("número da porta", AssertFlash(controller, result, "Index", "danger"));
        Assert.Empty(device.Handler.Requests);
    }

    private sealed class TestEnvironment(string name) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static DevelopmentController Development(DeviceScenario device, string? url = null, string environment = "Development")
    {
        var config = new ConfigurationManager();
        if (url != null)
            config["Demo:StubUrl"] = url;
        return device.Attach(new DevelopmentController(new StaticHttpClientFactory(device.Handler),
            new TestEnvironment(environment), config, NullLogger<DevelopmentController>.Instance));
    }

    private const string Status = """
        {"scenario":{"name":"slow","delayMs":120,"endpoint":"test.fcgi","responseBytes":2097152},
         "profile":{"name":"legacy"},"dataset_size":100,
         "requests":{"/z":{"count":2,"average_ms":1.5,"max_ms":3},
                     "/a":{"count":2,"average_ms":2,"max_ms":4},
                     "/b":{"count":5,"average_ms":3,"max_ms":7}}}
        """;
    private const string Catalog = """
        {"scenarios":["normal","slow"],"profiles":["legacy"],"dataset_sizes":[1,100]}
        """;

    private static void StubReads(DeviceScenario device, string status = Status, string catalog = Catalog)
    {
        device.Handler.Respond = request => new Uri(request.Url).AbsolutePath switch
        {
            "/__stub/status" => (HttpStatusCode.OK, status),
            "/__stub/catalog" => (HttpStatusCode.OK, catalog),
            _ => (HttpStatusCode.NotFound, "{}")
        };
    }

    private static void AssertReadsOnly(DeviceScenario device, string root)
    {
        Assert.All(device.Handler.Requests, request => Assert.Equal("GET", request.Method));
        Assert.Equal(new[] { root + "__stub/catalog", root + "__stub/status" },
            device.Handler.Requests.Select(request => request.Url).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Simulator_ProjectsCurrentSelectionsCatalogAndMetricsByCountThenPath()
    {
        var device = new DeviceScenario(connected: false);
        StubReads(device);
        var controller = Development(device, "http://localhost:6789/unused?ignored=1");
        controller.TempData["StatusMessage"] = "Teste";
        controller.TempData["StatusType"] = "success";
        var model = DeviceScenario.Model<SimulatorViewModel>(await controller.Simulator(TestContext.Current.CancellationToken));

        AssertReadsOnly(device, "http://localhost:6789/");
        Assert.Equal("http://localhost:6789/", model.StubUrl);
        Assert.True(model.IsReachable);
        Assert.Equal("Teste", model.StatusMessage);
        Assert.Equal("success", model.StatusType);
        Assert.Equal("slow", model.Scenario);
        Assert.Equal(model.Scenario, model.SelectedScenario);
        Assert.Equal("legacy", model.Profile);
        Assert.Equal(model.Profile, model.SelectedProfile);
        Assert.Equal(100, model.DatasetSize);
        Assert.Equal(model.DatasetSize, model.SelectedDatasetSize);
        Assert.Equal(120, model.DelayMilliseconds);
        Assert.Equal("test.fcgi", model.Endpoint);
        Assert.Equal(2_097_152, model.ResponseBytes);
        Assert.Equal(new[] { "normal", "slow" }, model.AvailableScenarios);
        Assert.Equal(new[] { "legacy" }, model.AvailableProfiles);
        Assert.Equal(new[] { 1, 100 }, model.AvailableDatasetSizes);
        Assert.Equal(new SimulatorRequestMetricViewModel[]
        {
            new("/b", 5, 3, 7), new("/a", 2, 2, 4), new("/z", 2, 1.5, 3)
        }, model.Requests);
    }

    [Theory]
    [InlineData("null", Catalog)]
    [InlineData(Status, "null")]
    [InlineData("{", Catalog)]
    [InlineData(Status, """{"dataset_sizes":["invalid"]}""")]
    public async Task Simulator_IncompleteOrInvalidResponsesKeepLocalOptions(string status, string catalog)
    {
        var device = new DeviceScenario();
        StubReads(device, status, catalog);
        var result = await Development(device).Simulator(TestContext.Current.CancellationToken);
        var model = DeviceScenario.Model<SimulatorViewModel>(result);
        AssertReadsOnly(device, "http://127.0.0.1:6600/");
        Assert.False(model.IsReachable);
        Assert.Equal("warning", model.StatusType);
        Assert.Contains("não está disponível", model.StatusMessage);
        Assert.Contains("network-drop", model.AvailableScenarios);
        Assert.Contains("idbox", model.AvailableProfiles);
        Assert.Equal(new[] { 1, 100, 1000, 10000, 100000 }, model.AvailableDatasetSizes);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task Simulator_UnavailableStubPreservesPreviousFeedbackAsWarning()
    {
        var device = new DeviceScenario();
        device.Handler.Respond = _ => (HttpStatusCode.ServiceUnavailable, "internal-marker");
        var controller = Development(device);
        controller.TempData["StatusMessage"] = "Anterior";
        var model = DeviceScenario.Model<SimulatorViewModel>(await controller.Simulator(TestContext.Current.CancellationToken));
        Assert.False(model.IsReachable);
        Assert.Equal("warning", model.StatusType);
        Assert.Equal("Anterior", model.StatusMessage);
        AssertReadsOnly(device, "http://127.0.0.1:6600/");
    }

    [Fact]
    public async Task SimulatorRoutes_AreUnavailableOutsideDevelopmentBeforeAnyRequest()
    {
        var device = new DeviceScenario();
        var controller = Development(device, environment: "Staging");
        var token = TestContext.Current.CancellationToken;
        Assert.IsType<NotFoundResult>(await controller.Simulator(token));
        Assert.IsType<NotFoundResult>(await controller.ApplyScenario(new(), token));
        Assert.IsType<NotFoundResult>(await controller.ResetSimulator(new(), token));
        Assert.Empty(device.Handler.Requests);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("https://localhost:6600")]
    [InlineData("http://stub.invalid:6600")]
    [InlineData("http://192.0.2.42:6600")]
    public async Task SimulatorRoutes_RejectInvalidBaseAddressBeforeSending(string url)
    {
        var device = new DeviceScenario();
        var controller = Development(device, url);
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.Simulator(token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.ApplyScenario(new(), token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.ResetSimulator(new(), token));
        Assert.Empty(device.Handler.Requests);
    }

    [Theory]
    [InlineData(" ", 0, 1048577, "null")]
    [InlineData("test.fcgi", 60000, 67108864, "\"test.fcgi\"")]
    public async Task ApplyScenario_AcceptsLimitsAndNormalizesBlankEndpoint(string endpoint, int delay, int bytes, string expected)
    {
        var device = new DeviceScenario();
        var controller = Development(device);
        var input = new SimulatorViewModel
        {
            SelectedScenario = "slow",
            DelayMilliseconds = delay,
            Endpoint = endpoint,
            ResponseBytes = bytes
        };
        Validate(controller, input);
        var result = await controller.ApplyScenario(input, TestContext.Current.CancellationToken);
        Assert.Contains("slow", AssertFlash(controller, result, "Simulator", "success"));
        AssertPost(device, "http://127.0.0.1:6600/__stub/scenario",
            $$"""{"name":"slow","delayMs":{{delay}},"endpoint":{{expected}},"responseBytes":{{bytes}}}""");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(10000)]
    [InlineData(100000)]
    public async Task ResetSimulator_SendsOnlyProfileAndSupportedSize(int size)
    {
        var device = new DeviceScenario();
        var controller = Development(device);
        var input = new SimulatorViewModel { SelectedProfile = "legacy", SelectedDatasetSize = size };
        Validate(controller, input);
        var result = await controller.ResetSimulator(input, TestContext.Current.CancellationToken);
        AssertFlash(controller, result, "Simulator", "success");
        AssertPost(device, "http://127.0.0.1:6600/__stub/reset", $$"""{"profile":"legacy","datasetSize":{{size}}}""");
    }

    [Theory]
    [InlineData(-1, 1048576)]
    [InlineData(60001, 67108865)]
    public async Task ApplyScenario_InvalidFieldsReloadWithoutMutation(int delay, int bytes)
    {
        var device = new DeviceScenario();
        StubReads(device);
        var controller = Development(device);
        var input = new SimulatorViewModel
        {
            SelectedScenario = " ",
            DelayMilliseconds = delay,
            Endpoint = new string('x', 257),
            ResponseBytes = bytes
        };
        Validate(controller, input);
        var result = await controller.ApplyScenario(input, TestContext.Current.CancellationToken);
        Assert.True(DeviceScenario.Model<SimulatorViewModel>(result).IsReachable);
        foreach (var field in new[] { "SelectedScenario", "DelayMilliseconds", "Endpoint", "ResponseBytes" })
            Assert.NotEmpty(controller.ModelState[field]!.Errors);
        AssertReadsOnly(device, "http://127.0.0.1:6600/");
    }

    [Theory]
    [InlineData("legacy", 99, "SelectedDatasetSize")]
    [InlineData(" ", 100, "SelectedProfile")]
    public async Task ResetSimulator_InvalidSelectionReloadsWithoutMutation(string profile, int size, string field)
    {
        var device = new DeviceScenario();
        StubReads(device);
        var controller = Development(device);
        var input = new SimulatorViewModel { SelectedProfile = profile, SelectedDatasetSize = size };
        Validate(controller, input);
        var result = await controller.ResetSimulator(input, TestContext.Current.CancellationToken);
        Assert.True(DeviceScenario.Model<SimulatorViewModel>(result).IsReachable);
        Assert.NotEmpty(controller.ModelState[field]!.Errors);
        AssertReadsOnly(device, "http://127.0.0.1:6600/");
    }

    [Theory]
    [InlineData(true, "reset", "reinicializar")]
    [InlineData(false, "scenario", "configurar")]
    public async Task SimulatorPost_FailureRedirectsWithoutRetryOrRawResponse(bool reset, string route, string reason)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("internal-marker", HttpStatusCode.ServiceUnavailable);
        var controller = Development(device);
        var token = TestContext.Current.CancellationToken;
        var result = reset ? await controller.ResetSimulator(new(), token) : await controller.ApplyScenario(new(), token);
        var message = AssertFlash(controller, result, "Simulator", "danger");
        Assert.Contains(reason, message);
        Assert.DoesNotContain("internal-marker", message);
        var request = Assert.Single(device.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal($"http://127.0.0.1:6600/__stub/{route}", request.Url);
    }
}
