using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.OperationModes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class OperationModesControllerTests
{
    private const string Empty = """{"devices":[]}""";
    private const string Match = """{"devices":[{"id":"42","name":"test","ip":"https://app.invalid"}]}""";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Timeout_ReadsBackWithoutRepeatingCreationOrApplyingProfile(bool pro)
    {
        using var db = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueJson(Empty);
        handler.EnqueueJson("{}", HttpStatusCode.GatewayTimeout);
        handler.EnqueueJson(Match);
        var controller = Create(db, handler);
        var model = Input();

        var result = pro ? await controller.ApplyPro(model) : await controller.ApplyEnterprise(model);

        Assert.Same(model, Assert.IsType<ViewResult>(result).Model);
        Assert.Equal(new[] { "/load_objects.fcgi", "/create_objects.fcgi", "/load_objects.fcgi" }, Operations(handler));
        Assert.Equal(42L, model.ExistingDeviceId);
        Assert.True(model.ReuseExistingDevice);
        Assert.False(model.ConfirmOnlinePrerequisites);
        Assert.Contains("Servidor encontrado", model.ReconciliationMessage);
        using var query = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal(model.ServerUrl, query.RootElement.GetProperty("where").GetProperty("devices").GetProperty("ip").GetString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"devices":[],"error":"failed"}""")]
    [InlineData("""{"devices":[{"id":0,"name":"test","ip":"https://app.invalid"}]}""")]
    [InlineData("""{"devices":[{"id":1,"name":"other","ip":"https://app.invalid"}]}""")]
    [InlineData("""{"devices":[{"id":1,"name":"test","ip":"https://app.invalid"},{"id":2,"name":"test","ip":"https://app.invalid"}]}""")]
    public async Task AmbiguousLookup_BlocksWritesAndClearsStaleSelection(string response)
    {
        using var db = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueJson(response);
        handler.EnqueueJson("""{"online_client":{"server_id":"99"}}""");
        var model = Input();
        model.ExistingDeviceId = 99;
        var controller = Create(db, handler);
        controller.ModelState.SetModelValue(nameof(model.ExistingDeviceId), "99", "99");

        await controller.ApplyEnterprise(model);

        Assert.Equal(new[] { "/load_objects.fcgi" }, Operations(handler));
        Assert.Contains("ambíguo", model.ReconciliationMessage);
        Assert.Null(model.ExistingDeviceId);
        Assert.False(controller.ModelState.ContainsKey(nameof(model.ExistingDeviceId)));
    }

    [Fact]
    public async Task MissingCreationId_EmptyReadBackDoesNotTriggerSecondCreate()
    {
        using var db = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueJson(Empty);
        handler.EnqueueJson("""{"ids":[]}""");
        handler.EnqueueJson(Empty);
        var model = Input();

        await Create(db, handler).ApplyPro(model);

        Assert.Equal(new[] { "/load_objects.fcgi", "/create_objects.fcgi", "/load_objects.fcgi" }, Operations(handler));
        Assert.Contains("ambíguo", model.ReconciliationMessage);
        Assert.Null(model.ExistingDeviceId);
        Assert.True(model.ReuseExistingDevice);
    }

    [Fact]
    public async Task FreshSubmission_FindsPriorCreation_AndRequiresExplicitReuse()
    {
        using var db = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueJson(Match);
        var model = Input();
        var controller = Create(db, handler);

        await controller.ApplyPro(model);
        Assert.Equal(new[] { "/load_objects.fcgi" }, Operations(handler));
        Assert.Equal(42L, model.ExistingDeviceId);

        var confirmed = Input();
        confirmed.ReuseExistingDevice = true;
        confirmed.ExistingDeviceId = model.ExistingDeviceId;
        await controller.ApplyPro(confirmed);
        Assert.Equal(new[] { "/load_objects.fcgi", "/set_configuration.fcgi" }, Operations(handler));
        Assert.Equal("success", confirmed.ResultStatusType);
    }

    [Fact]
    public async Task ConfigurationFailure_PreservesConfirmedId()
    {
        using var db = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueJson(Empty);
        handler.EnqueueJson("""{"ids":[42]}""");
        handler.EnqueueJson("{}", HttpStatusCode.GatewayTimeout);
        var model = Input();

        await Create(db, handler).ApplyEnterprise(model);

        Assert.Equal(new[] { "/load_objects.fcgi", "/create_objects.fcgi", "/set_configuration.fcgi" }, Operations(handler));
        Assert.True(model.ReuseExistingDevice);
        Assert.Equal(42L, model.ExistingDeviceId);
        Assert.Contains("reutilize", model.ErrorMessage);
    }

    [Fact]
    public async Task ConcurrentCreation_SecondRequestWaitsAndFindsFirstServer()
    {
        using var db = new SqliteTestDatabase();
        using var otherDb = new SqliteTestDatabase();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new RecordingHttpMessageHandler
        {
            BeforeSend = () =>
            {
                entered.TrySetResult();
                return resume.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }
        };
        first.EnqueueJson(Empty);
        first.EnqueueJson("""{"ids":[42]}""");
        var other = new RecordingHttpMessageHandler();
        other.EnqueueJson(Match);
        var pending = Create(db, first).ApplyPro(Input());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var model = Input();
        var concurrent = Create(otherDb, other).ApplyEnterprise(model);
        var waited = other.Requests.Count == 0 && !concurrent.IsCompleted;
        resume.SetResult();
        await Task.WhenAll(pending, concurrent);
        Assert.True(waited);
        Assert.Contains("/create_objects.fcgi", Operations(first));
        Assert.Equal(new[] { "/load_objects.fcgi" }, Operations(other));
        Assert.Equal(42L, model.ExistingDeviceId);
    }

    [Theory]
    [InlineData("standalone", "0", "1")]
    [InlineData("pro", "1", "1")]
    [InlineData("enterprise", "1", "0")]
    public async Task ApplyProfile_WritesOnceAndDisplaysReadback(string profile, string online, string local)
    {
        using var db = new SqliteTestDatabase();
        var config = JsonSerializer.Serialize(new
        {
            general = new { online, local_identification = local },
            online_client = new { server_id = "42" }
        });
        var handler = Device(config);
        var controller = Create(db, handler);
        var model = Input();
        model.ReuseExistingDevice = true;
        model.ExistingDeviceId = 42;

        var result = profile switch
        {
            "pro" => await controller.ApplyPro(model),
            "enterprise" => await controller.ApplyEnterprise(model),
            _ => await controller.ApplyStandalone(model)
        };

        Assert.Same(model, Assert.IsType<ViewResult>(result).Model);
        Assert.Equal(new[] { "/set_configuration.fcgi" }, Operations(handler));
        using var body = JsonDocument.Parse(handler.Requests[0].Body);
        var general = body.RootElement.GetProperty("general");
        Assert.Equal(online, general.GetProperty("online").GetString());
        Assert.Equal(local, general.GetProperty("local_identification").GetString());
        if (online == "1")
            Assert.Equal("42", body.RootElement.GetProperty("online_client").GetProperty("server_id").ToString());
        Assert.Equal("success", model.ResultStatusType);
        Assert.Equal(profile, model.CurrentModeKey);
        Assert.True(model.SessionValidated);
        Assert.Equal("Fixture", model.DetectedProductModel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlineWithoutConfirmation_OnlyReadsState(bool pro)
    {
        using var db = new SqliteTestDatabase();
        var handler = Device("{}");
        var controller = Create(db, handler);
        var model = Input();
        model.ConfirmOnlinePrerequisites = false;

        var result = pro ? await controller.ApplyPro(model) : await controller.ApplyEnterprise(model);

        Assert.Same(model, Assert.IsType<ViewResult>(result).Model);
        Assert.Contains("Confirme", model.ErrorMessage);
        Assert.Empty(Operations(handler));
        Assert.Equal("unknown", model.CurrentModeKey);
        Assert.True(model.SessionValidated);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"error":"private-marker","session_is_valid":true}""")]
    [InlineData(HttpStatusCode.OK, """{"session_is_valid":false,"session_is_valid":true}""")]
    [InlineData(HttpStatusCode.Accepted, """{"session_is_valid":true}""")]
    [InlineData(HttpStatusCode.OK, """{"valid":true}""")]
    public async Task ValidateSession_UsesSingleInconclusiveReplyForSummaryAndResult(HttpStatusCode code, string reply)
    {
        using var db = new SqliteTestDatabase();
        using var handler = new RecordingHttpMessageHandler
        {
            Respond = request => new Uri(request.Url).AbsolutePath == "/session_is_valid.fcgi"
                ? (code, reply) : (HttpStatusCode.OK, "{}")
        };
        var model = Input();
        model.SessionValidated = true;
        model.ResponseJson = "old";
        await Create(db, handler).ValidateSession(model);
        Assert.Single(handler.Requests, request => new Uri(request.Url).AbsolutePath == "/session_is_valid.fcgi");
        Assert.False(model.SessionValidated);
        Assert.Contains("não pôde ser confirmada", model.SessionStatusSummary);
        Assert.Equal("warning", model.ResultStatusType);
        Assert.Empty(model.ResponseJson);
    }

    [Theory]
    [InlineData("""{"session_is_valid":true}""", "success", "validada", true)]
    [InlineData("""{"session_is_valid":true,"extra":"private-marker"}""", "success", "validada", true)]
    [InlineData("""{"session_is_valid":false}""", "warning", "inválida", false)]
    [InlineData("{}", "warning", "não informou", false)]
    public async Task ValidateSession_IncompleteConfigurationDoesNotImplyStandalone(
        string session, string status, string message, bool valid)
    {
        using var db = new SqliteTestDatabase();
        var handler = Device("""{"general":{"online":"0"}}""", session);
        var model = Input();

        await Create(db, handler).ValidateSession(model);

        Assert.Equal(status, model.ResultStatusType);
        Assert.Contains(message, model.ResultMessage);
        Assert.Equal(valid, model.SessionValidated);
        Assert.Single(handler.Requests, request => new Uri(request.Url).AbsolutePath == "/session_is_valid.fcgi");
        Assert.DoesNotContain("private-marker", model.ResponseJson);
        Assert.Equal("unknown", model.CurrentModeKey);
        Assert.Empty(Operations(handler));
    }

    [Theory]
    [InlineData("standalone")]
    [InlineData("pro")]
    [InlineData("enterprise")]
    [InlineData("license-pro")]
    [InlineData("license-enterprise")]
    [InlineData("session")]
    public async Task DisconnectedActions_DoNotContactDevice(string action)
    {
        using var db = new SqliteTestDatabase();
        var handler = Device("{}");
        var controller = Create(db, handler);
        controller.HttpContext.Session.Clear();
        var model = Input();
        var result = action switch
        {
            "standalone" => await controller.ApplyStandalone(model),
            "pro" => await controller.ApplyPro(model),
            "enterprise" => await controller.ApplyEnterprise(model),
            "license-pro" => await controller.UpgradeProLicense(model),
            "license-enterprise" => await controller.UpgradeEnterpriseLicense(model),
            _ => await controller.ValidateSession(model)
        };
        Assert.Same(model, Assert.IsType<ViewResult>(result).Model);
        Assert.False(model.IsConnected);
        Assert.False(model.SessionValidated);
        Assert.Equal("unknown", model.CurrentModeKey);
        Assert.Contains("conectar", model.ErrorMessage);
        Assert.Empty(model.RecentSignals);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.OK)]
    [InlineData(true, HttpStatusCode.BadRequest)]
    [InlineData(false, HttpStatusCode.BadRequest)]
    public async Task License_RequiresSelectedValueAndNeverRetries(bool pro, HttpStatusCode? status)
    {
        using var db = new SqliteTestDatabase();
        var handler = Device("{}");
        var read = handler.Respond!;
        var path = pro ? "/upgrade_ten_thousand_face_templates.fcgi" : "/idflex_upgrade_enterprise.fcgi";
        handler.Respond = request => new Uri(request.Url).AbsolutePath == path
            ? (status ?? HttpStatusCode.BadRequest, status == HttpStatusCode.OK ? "{}" : "internal-detail")
            : read(request);
        var model = Input();
        var selected = status.HasValue ? Guid.NewGuid().ToString("N") : " ";
        model.ProLicensePassword = pro ? selected : Guid.NewGuid().ToString("N");
        model.EnterpriseLicensePassword = pro ? Guid.NewGuid().ToString("N") : selected;
        var controller = Create(db, handler);
        var result = pro ? await controller.UpgradeProLicense(model) : await controller.UpgradeEnterpriseLicense(model);
        Assert.Same(model, Assert.IsType<ViewResult>(result).Model);
        Assert.Equal("licenses", model.ActiveSection);
        var upgrades = handler.Requests.Where(r => new Uri(r.Url).AbsolutePath.Contains("upgrade", StringComparison.Ordinal));
        if (!status.HasValue)
        {
            Assert.Empty(upgrades);
            Assert.Contains("Informe", model.ErrorMessage);
            return;
        }
        var request = Assert.Single(upgrades);
        Assert.Equal(path, new Uri(request.Url).AbsolutePath);
        Assert.Equal("POST", request.Method);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Single(body.RootElement.EnumerateObject());
        Assert.Equal(selected, body.RootElement.GetProperty("password").GetString());
        Assert.DoesNotContain(selected, request.Url);
        Assert.DoesNotContain("internal-detail", model.ErrorMessage ?? "");
        Assert.Equal(status == HttpStatusCode.OK, model.ResultStatusType == "success");
        if (status != HttpStatusCode.OK)
            Assert.False(string.IsNullOrWhiteSpace(model.ErrorMessage));
    }

    [Theory]
    [InlineData(true, 0L, "test", "https://app.invalid")]
    [InlineData(true, null, "test", "https://app.invalid")]
    [InlineData(false, null, " ", "https://app.invalid")]
    [InlineData(false, null, "test", " ")]
    public async Task InvalidServer_DoesNotCreateOrConfigure(bool reuse, long? id, string name, string url)
    {
        using var db = new SqliteTestDatabase();
        var handler = Device("{}");
        var model = Input();
        model.ReuseExistingDevice = reuse;
        model.ExistingDeviceId = id;
        model.ServerName = name;
        model.ServerUrl = url;
        await Create(db, handler).ApplyPro(model);
        Assert.False(string.IsNullOrWhiteSpace(model.ErrorMessage));
        Assert.Empty(Operations(handler));
    }

    [Theory]
    [InlineData("standalone")]
    [InlineData("pro")]
    [InlineData("enterprise")]
    public async Task RejectedConfiguration_NoRetryAndNoFalseSuccess(string profile)
    {
        using var db = new SqliteTestDatabase();
        var handler = Device("{}");
        var read = handler.Respond!;
        handler.Respond = request => new Uri(request.Url).AbsolutePath == "/set_configuration.fcgi"
            ? (HttpStatusCode.BadRequest, "internal-detail") : read(request);
        var model = Input();
        model.ReuseExistingDevice = true;
        model.ExistingDeviceId = 42;
        var controller = Create(db, handler);
        var result = profile switch
        {
            "pro" => await controller.ApplyPro(model),
            "enterprise" => await controller.ApplyEnterprise(model),
            _ => await controller.ApplyStandalone(model)
        };
        Assert.Same(model, Assert.IsType<ViewResult>(result).Model);
        Assert.Equal(new[] { "/set_configuration.fcgi" }, Operations(handler));
        Assert.False(string.IsNullOrWhiteSpace(model.ErrorMessage));
        Assert.DoesNotContain("internal-detail", model.ErrorMessage);
        Assert.NotEqual("success", model.ResultStatusType);
    }

    [Fact]
    public async Task Index_keeps_rare_callback_readiness_beyond_the_six_signal_window()
    {
        using var db = new SqliteTestDatabase();
        var first = DateTime.UnixEpoch;
        for (var i = 0; i < 9; i++)
        {
            db.Context.MonitorEvents.Add(new()
            {
                EventId = Guid.NewGuid(),
                EventType = i switch
                {
                    0 => "monitor:/DEVICE_IS_ALIVE.fcgi",
                    8 => "monitor:/new_card.fcgi/other",
                    _ => "monitor:/new_card.fcgi"
                },
                ReceivedAt = first.AddMinutes(Math.Min(i, 6)),
                DeviceId = $"fixture-{i}"
            });
        }
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var result = await Create(db, Device("{}")).Index();
        var model = Assert.IsType<OperationModesViewModel>(Assert.IsType<ViewResult>(result).Model);
        Assert.Equal(new[] { 6, 6, 5, 4, 3, 2 }.Select(i => first.AddMinutes(i)),
            model.RecentSignals.Select(signal => signal.ReceivedAt));
        Assert.All(model.RecentSignals, signal => Assert.Equal("Cartão online", signal.Label));
        var repository = new MonitorEventRepository(db.Context, NullLogger<MonitorEventRepository>.Instance);
        var tied = (await repository.GetRecentMonitorEventsAsync())
            .Where(evt => evt.DeviceId is "fixture-6" or "fixture-7")
            .Select(evt => $"Evento recebido do device {evt.DeviceId}.");
        Assert.Equal(tied, model.RecentSignals.Take(2).Select(signal => signal.Description));
        var keepAlive = Assert.Single(model.Readiness, item => item.Path.EndsWith("/device_is_alive.fcgi", StringComparison.Ordinal));
        Assert.Equal(first, keepAlive.LastReceivedAt);
        Assert.Equal("success", keepAlive.Tone);
        Assert.Equal(3, model.Readiness.Count(item => item.LastReceivedAt is null && item.Tone == "neutral"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Index_BlankEventTypeDoesNotCountAsCallback(string eventType)
    {
        using var db = new SqliteTestDatabase();
        db.Context.MonitorEvents.Add(new() { EventId = Guid.NewGuid(), EventType = eventType, ReceivedAt = DateTime.UnixEpoch });
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var result = await Create(db, Device("{}")).Index();
        var model = Assert.IsType<OperationModesViewModel>(Assert.IsType<ViewResult>(result).Model);
        Assert.Empty(model.RecentSignals);
        Assert.Equal(5, model.Readiness.Count);
        Assert.All(model.Readiness, item => Assert.Null(item.LastReceivedAt));
    }

    [Fact]
    public async Task Index_ReportsLatestPerCallbackAndSixNewestRelevantSignals()
    {
        using var db = new SqliteTestDatabase();
        string[] paths = ["/new_card.fcgi", "/new_card.fcgi", "/device_is_alive.fcgi",
            "/new_biometric_image.fcgi", "/new_user_identified.fcgi", "/NEW_CARD.FCGI",
            "/api/notifications/operation_mode", "/unrelated", ""];
        for (var index = 0; index < paths.Length; index++)
        {
            db.Context.MonitorEvents.Add(new()
            {
                EventId = Guid.NewGuid(),
                EventType = paths[index].Length == 0 ? string.Empty : "POST " + paths[index],
                ReceivedAt = DateTime.UnixEpoch.AddMinutes(index),
                DeviceId = index == 6 ? "" : "fixture"
            });
        }
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var result = await Create(db, Device("{}")).Index();
        var model = Assert.IsType<OperationModesViewModel>(Assert.IsType<ViewResult>(result).Model);
        Assert.Equal(5, model.Readiness.Count);
        Assert.All(model.Readiness, item => Assert.Equal("success", item.Tone));
        var card = Assert.Single(model.Readiness, item => item.Path.EndsWith("/new_card.fcgi", StringComparison.Ordinal));
        Assert.Equal(DateTime.UnixEpoch.AddMinutes(5), card.LastReceivedAt);
        Assert.Equal(new[] { "Monitor de modo", "Cartão online", "Usuário identificado (Pro)", "Imagem biométrica", "Keep-alive", "Cartão online" },
            model.RecentSignals.Select(item => item.Label));
        Assert.Equal("danger", model.RecentSignals[0].Tone);
        Assert.Contains("sem identificação", model.RecentSignals[0].Description);
        Assert.Contains("fixture", model.RecentSignals[1].Description);
    }

    private static RecordingHttpMessageHandler Device(string config, string session = """{"session_is_valid":true}""") =>
        new()
        {
            Respond = request => new Uri(request.Url).AbsolutePath switch
            {
                "/get_configuration.fcgi" => (HttpStatusCode.OK, config),
                "/set_configuration.fcgi" => (HttpStatusCode.OK, "{}"),
                "/session_is_valid.fcgi" => (HttpStatusCode.OK, session),
                "/system_information.fcgi" => (HttpStatusCode.OK, """{"product_name":"Fixture"}"""),
                _ => (HttpStatusCode.NotFound, "{}")
            }
        };

    private static string[] Operations(RecordingHttpMessageHandler handler) =>
        handler.Requests.Select(request => new Uri(request.Url).AbsolutePath)
            .Where(path => path is "/load_objects.fcgi" or "/create_objects.fcgi" or "/set_configuration.fcgi")
            .ToArray();

    private static OperationModesViewModel Input() => new()
    {
        ConfirmOnlinePrerequisites = true,
        ServerName = "test",
        ServerUrl = "https://app.invalid"
    };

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
