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
