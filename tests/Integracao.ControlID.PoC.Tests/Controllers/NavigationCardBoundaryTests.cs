using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Navigation;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.GuardianApi;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Cards;
using Integracao.ControlID.PoC.ViewModels.Home;
using Integracao.ControlID.PoC.ViewModels.Shared;
using Integracao.ControlID.PoC.ViewModels.Users;
using Integracao.ControlID.PoC.ViewModels.Workspace;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class NavigationCardBoundaryTests
{
    [Theory]
    [InlineData("  cartões RFID ")]
    [InlineData(" VIGÊNCIA ")]
    [InlineData(" Cards ")]
    public void Workspace_intersects_domain_with_label_description_or_tags(string query)
    {
        using var controller = new WorkspaceController(new NavigationCatalogService());
        var result = Model<WorkspaceExplorerViewModel>(controller.Index("PEOPLE", query));

        Assert.Equal("Cards", Assert.Single(result.Modules).Controller);
        Assert.Equal(query, result.SearchTerm);
        Assert.Empty(Model<WorkspaceExplorerViewModel>(controller.Index("missing", query)).Modules);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"cards":{}}""")]
    [InlineData("""{"cards":[],"cards":[]}""")]
    [InlineData("""{"cards":[],"error":"unconfirmed"}""")]
    public async Task Missing_or_ambiguous_collection_is_inconclusive(string body)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(body);
        using var controller = device.Attach(new CardsController(device.Api, NullLogger<CardsController>.Instance));

        var list = Model<CardListViewModel>(await controller.Index());

        Assert.Empty(list.Cards);
        Assert.Contains("Consulta indisponível", list.ErrorMessage);
    }

    [Fact]
    public async Task Invalid_numeric_fields_allow_aliases_and_default_only_unresolved_values()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""
            {"cards":[
                {"id":7,"user_id":false,"userId":"12","begin_time":"bad","beginTime":60,"end_time":false},
                {"id":8,"user_id":"bad","value":"synthetic"}
            ]}
            """);
        using var controller = device.Attach(new CardsController(device.Api, NullLogger<CardsController>.Instance));

        var list = Model<CardListViewModel>(await controller.Index());

        Assert.Collection(list.Cards,
            first =>
            {
                Assert.Equal(8, first.Id);
                Assert.Equal(0, first.UserId);
            },
            second =>
            {
                Assert.Equal(7, second.Id);
                Assert.Equal(12, second.UserId);
                Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(60).LocalDateTime, second.BeginTime);
                Assert.Null(second.EndTime);
            });
    }

    [Theory]
    [InlineData(false, "Erro ao criar cartão")]
    [InlineData(true, "Erro ao atualizar cartão")]
    public async Task Client_setup_failure_preserves_form_without_exposing_diagnostics(bool edit, string prefix)
    {
        var device = new DeviceScenario();
        var log = new RecordingLog<CardsController>(Microsoft.Extensions.Logging.LogLevel.Error);
        using var controller = device.Attach(new CardsController(FailingApi(device), log));
        var form = new CardEditViewModel { Id = edit ? 7 : null, UserId = 12, Value = "123", Type = "RFID" };

        var result = edit ? await controller.Edit(7, form) : await controller.Create(form);

        AssertSafeCardLog(log);
        Assert.Same(form, Model<CardEditViewModel>(result));
        var message = Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage;
        Assert.Contains(prefix, message);
        Assert.DoesNotContain("internal-detail", message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task User_write_client_failure_preserves_form_and_omits_private_details(bool edit)
    {
        var device = new DeviceScenario();
        var log = new RecordingLog<UsersController>(Microsoft.Extensions.Logging.LogLevel.Error);
        using var controller = device.Attach(new UsersController(FailingApi(device), log));
        var form = new UserEditViewModel { Id = edit ? 7 : null, Name = "SyntheticName", Registration = "U-99" };

        var result = edit ? await controller.Edit(7, form) : await controller.Create(form);

        Assert.Same(form, Model<UserEditViewModel>(result));
        var message = Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage;
        Assert.Contains("Confira a lista de usuários", message);
        Assert.DoesNotContain("internal-detail", message);
        Assert.Empty(log.Exceptions);
        var entry = Assert.Single(log.Messages);
        Assert.Contains(nameof(FormatException), entry);
        Assert.DoesNotContain("internal-detail", entry);
        Assert.DoesNotContain(form.Name, entry);
        Assert.DoesNotContain(form.Registration, entry);
        Assert.Empty(device.Handler.Requests);
    }

    private static void AssertSafeCardLog(RecordingLog<CardsController> log)
    {
        Assert.Empty(log.Exceptions);
        var entry = Assert.Single(log.Messages);
        Assert.Contains(nameof(FormatException), entry);
        Assert.DoesNotContain("internal-detail", entry);
    }

    [Fact]
    public async Task Failed_delete_returns_to_list_with_safe_danger_feedback()
    {
        var device = new DeviceScenario();
        var log = new RecordingLog<CardsController>(Microsoft.Extensions.Logging.LogLevel.Error);
        using var controller = device.Attach(new CardsController(FailingApi(device), log));

        var result = await controller.DeleteConfirmed(7);

        AssertSafeCardLog(log);
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        var message = Assert.IsType<string>(controller.TempData["StatusMessage"]);
        Assert.Contains("Erro ao excluir cartão", message);
        Assert.DoesNotContain("internal-detail", message);
    }

    [Theory]
    [InlineData(false, "warning", "resposta inválida")]
    [InlineData(true, "danger", "Falha ao testar comunicação")]
    public async Task Empty_connection_response_or_failed_probe_keeps_current_session(
        bool probe, string tone, string expected)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("");
        using var controller = Home(device, probe ? FailingApi(device) : device.Api);
        var panel = new ConnectionPanelViewModel { Host = "other.local", Scheme = "http", Port = 80, ReturnUrl = "/Workspace" };

        var result = probe ? await controller.TestDeviceConnectivity(panel) : await controller.ConnectToDevice(panel);

        Assert.Equal(panel.ReturnUrl, Assert.IsType<RedirectResult>(result).Url);
        Assert.Equal(tone, controller.TempData["StatusType"]);
        var message = Assert.IsType<string>(controller.TempData["StatusMessage"]);
        Assert.Contains(expected, message);
        Assert.DoesNotContain("internal-detail", message);
        Assert.True(device.Api.TryGetConnection(out var address, out _));
        Assert.Equal("http://device.local", address);
    }

    [Theory]
    [InlineData(92)]
    [InlineData(93)]
    public async Task Dashboard_truncates_only_payloads_beyond_preview_limit(int length)
    {
        using var database = new SqliteTestDatabase();
        var payload = new string('x', length);
        database.Context.MonitorEvents.Add(new MonitorEventLocal
        {
            EventId = Guid.NewGuid(),
            EventType = "synthetic",
            Payload = payload,
            RawJson = "{}",
            Status = "received",
            ReceivedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow
        });
        database.Context.SaveChanges();
        var device = new DeviceScenario(false);
        using var controller = Home(device, device.Api, database);

        var dashboard = Model<HomeDashboardViewModel>(await controller.Index());

        var preview = length == 92 ? payload : payload[..89] + "...";
        Assert.Equal("Payload: " + preview, Assert.Single(dashboard.RecentActivities).Description);
    }

    [Fact]
    public async Task Dashboard_OrdersMixedSourcesAndDistinguishesPendingFromMissingStatus()
    {
        using var database = new SqliteTestDatabase();
        var start = DateTime.UnixEpoch;
        database.Context.MonitorEvents.Add(new MonitorEventLocal
        {
            EventId = Guid.NewGuid(),
            ReceivedAt = start.AddMinutes(1),
            EventType = "",
            Payload = ""
        });
        database.Context.PushCommands.AddRange(
            new PushCommandLocal { CommandId = Guid.NewGuid(), ReceivedAt = start, CommandType = "", Status = "" },
            new PushCommandLocal { CommandId = Guid.NewGuid(), ReceivedAt = start.AddMinutes(2), CommandType = "fixture", Status = "pending" });
        await database.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var device = new DeviceScenario(false);
        using var controller = Home(device, device.Api, database);
        var dashboard = Model<HomeDashboardViewModel>(await controller.Index());
        Assert.Collection(dashboard.RecentActivities,
            pending =>
            {
                Assert.Equal("fixture", pending.Title);
                Assert.Equal("warning", pending.Tone);
                Assert.Equal("Status atual: pending", pending.Description);
            },
            monitor =>
            {
                Assert.Equal("Evento oficial recebido", monitor.Title);
                Assert.Equal("Evento persistido pela trilha oficial de monitor.", monitor.Description);
                Assert.Equal("/OfficialEvents", monitor.Href);
            },
            unknown =>
            {
                Assert.Equal("Comando push enfileirado", unknown.Title);
                Assert.Equal("Comando aguardando processamento.", unknown.Description);
                Assert.Equal("neutral", unknown.Tone);
                Assert.Equal("/PushCenter", unknown.Href);
            });
    }

    private static HomeController Home(DeviceScenario device, OfficialControlIdApiService api,
        SqliteTestDatabase? database = null)
    {
        var navigation = new NavigationCatalogService();
        var controller = device.Attach(new HomeController(NullLogger<HomeController>.Instance, api,
            new ControlIdSystemClient(api), new OfficialApiCatalogService(),
            database == null ? null! : new MonitorEventRepository(database.Context, NullLogger<MonitorEventRepository>.Instance),
            database == null ? null! : new PushCommandRepository(database.Context, NullLogger<PushCommandRepository>.Instance),
            navigation, new PageShellService(navigation, new ControlIdInputSanitizer())));
        controller.Url = new StaticUrlHelper(controller.ControllerContext);
        return controller;
    }

    // Transport errors become API results; client creation fails before that translation.
    private static OfficialControlIdApiService FailingApi(DeviceScenario device)
    {
        var accessor = new ContextAccessor(device.Context);
        var sanitizer = new ControlIdInputSanitizer();
        var invoker = new OfficialApiInvokerService(new FailedFactory(), NullLogger<OfficialApiInvokerService>.Instance,
            sanitizer, new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(new ControlIdCircuitBreakerOptions())),
            new OfficialApiConcurrencyLimiter(Microsoft.Extensions.Options.Options.Create(new ControlIdConcurrencyOptions())),
            accessor, new ConfigurationBuilder().Build());
        return new OfficialControlIdApiService(accessor, new OfficialApiCatalogService(), invoker,
            sanitizer, NullLogger<OfficialControlIdApiService>.Instance);
    }

    private sealed class ContextAccessor(HttpContext context) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = context;
    }

    private sealed class FailedFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new FormatException("internal-detail");
    }
}
