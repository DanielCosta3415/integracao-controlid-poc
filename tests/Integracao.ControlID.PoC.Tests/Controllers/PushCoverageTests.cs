using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Callbacks;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Push;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Push;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class PushCoverageTests : IDisposable
{
    private const string CommandHeader = "X-ControlID-Command-Id";
    private const string QueueMarker = "push-queue:v2";
    private readonly SqliteTestDatabase _database = new();

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task Index_ShowsQueueFeedbackAndHidesInternalMarker()
    {
        var controller = CreateController();
        var empty = Model<PushEventListViewModel>(await controller.Index());
        Assert.Empty(empty.Events);
        Assert.Empty(empty.StatusMessage);
        Assert.Empty(empty.StatusType);

        var input = new PushQueueCommandViewModel { DeviceId = "device-1", UserId = "synthetic", Payload = "{}" };
        AssertIndexRedirect(await controller.Queue(input));

        var list = Model<PushEventListViewModel>(await controller.Index());
        Assert.Equal("success", list.StatusType);
        Assert.Equal("Comando push enfileirado com sucesso.", list.StatusMessage);
        Assert.Equal(LocalDataQueryLimits.DefaultListLimit, list.DisplayLimit);
        Assert.Equal(1, list.TotalCount);
        var item = Assert.Single(list.Events);
        var stored = await SingleStoredAsync();
        Assert.Equal(stored.CommandId, item.EventId);
        Assert.Equal(stored.ReceivedAt, item.ReceivedAt);
        Assert.Equal(input.CommandType, item.CommandType);
        Assert.Equal(input.UserId, item.UserId);
        Assert.Equal(input.DeviceId, item.DeviceId);
        Assert.Equal(input.Payload, item.Payload);
        Assert.Equal(PushCommandStatuses.Queued, item.Status);
        Assert.Equal(QueueMarker, stored.RawJson);
        Assert.Empty(item.RawJson);
    }

    [Fact]
    public async Task Details_RejectsAbsentOrUnknownIdAndPreservesLegacyEnvelope()
    {
        const string envelope = "{\"type\":\"legacy\"}";
        var command = await SeedAsync(PushCommandStatuses.Received, envelope);
        var controller = CreateController();

        Assert.IsType<NotFoundResult>(await controller.Details(null));
        Assert.IsType<NotFoundResult>(await controller.Details(Guid.NewGuid()));
        var item = Model<PushEventViewModel>(await controller.Details(command.CommandId));
        Assert.Equal(command.CommandId, item.EventId);
        Assert.Equal(envelope, item.RawJson);
        Assert.Equal(command.Payload, item.Payload);
    }

    [Fact]
    public async Task Queue_InvalidModelRedisplaysInputAndExistingHistoryWithoutInserting()
    {
        var existing = await SeedAsync();
        var controller = CreateController();
        var input = new PushQueueCommandViewModel { DeviceId = string.Empty, Payload = "{}" };
        controller.ModelState.AddModelError("QueueCommand.DeviceId", "Required");

        var view = Assert.IsType<ViewResult>(await controller.Queue(input));
        Assert.Equal("Index", view.ViewName);
        var list = Assert.IsType<PushEventListViewModel>(view.Model);
        Assert.Same(input, list.QueueCommand);
        Assert.Equal("Revise os dados do comando antes de enfileirar.", list.ErrorMessage);
        Assert.Equal(existing.CommandId, Assert.Single(list.Events).EventId);
        Assert.Equal(1, list.TotalCount);
        Assert.Equal(existing.CommandId, (await SingleStoredAsync()).CommandId);
    }

    [Fact]
    public async Task Poll_BindsUntargetedBlankCommandOnceAndResultConfirmsFailure()
    {
        var command = await SeedAsync(device: "", payload: " ");
        var poll = CreateController("?deviceid=device-1");
        var content = Assert.IsType<ContentResult>(await poll.Poll(null, "device-1"));
        Assert.Equal("{}", content.Content);
        Assert.Equal("application/json; charset=utf-8", content.ContentType);
        Assert.Equal("no-store", poll.Response.Headers.CacheControl.ToString());
        Assert.Equal(command.CommandId.ToString(), poll.Response.Headers[CommandHeader].ToString());
        var delivered = await SingleStoredAsync();
        Assert.Equal("device-1", delivered.DeviceId);
        Assert.Equal(PushCommandStatuses.DeliveryUncertain, delivered.Status);

        var retry = CreateController();
        var empty = Assert.IsType<OkObjectResult>(await retry.Poll(null, null));
        Assert.Equal("{}", JsonSerializer.Serialize(empty.Value));
        Assert.False(retry.Response.Headers.ContainsKey(CommandHeader));

        var query = $"?command_id={command.CommandId}&status=error";
        var result = CreateController(query);
        result.Request.Body = new MemoryStream("{\"ok\":false}"u8.ToArray());
        Assert.IsType<OkResult>(await result.Result(command.CommandId));
        Assert.IsType<ConflictObjectResult>(await CreateController(query).Result(command.CommandId));
        var confirmed = await SingleStoredAsync();
        Assert.Equal(command.CommandId, confirmed.CommandId);
        Assert.Equal(PushCommandStatuses.Failed, confirmed.Status);
        Assert.Equal(QueueMarker + "\n{\"ok\":false}", confirmed.RawJson);
        var details = Model<PushEventViewModel>(await result.Details(command.CommandId));
        Assert.Equal("{\"ok\":false}", details.RawJson);
    }

    [Theory]
    [InlineData(false, "Callback shared key is missing.")]
    [InlineData(true, "Callback signature headers are missing.")]
    public async Task Ingress_RejectsMissingCredentialsBeforeDeliveryOrInsertion(bool signed, string message)
    {
        var command = await SeedAsync();
        var security = new CallbackSecurityOptions
        {
            SharedKey = Guid.NewGuid().ToString(),
            RequireSharedKey = !signed,
            RequireSignedRequests = signed
        };
        var poll = CreateController(security: security);
        AssertError(await poll.Poll(null, null), 401, message);
        Assert.False(poll.Response.Headers.ContainsKey(CommandHeader));
        AssertError(await CreateController(security: security).Result(null), 401, message);
        await AssertUnchangedAsync(command);
    }

    [Theory]
    [InlineData("?device_id=device-1&deviceid=device-2", 400)]
    [InlineData("?device_id=device-2", 403)]
    public async Task DeviceClaim_InvalidOrForeignCannotConsumeQueueOrInsertResult(string query, int status)
    {
        var command = await SeedAsync();
        var poll = CreateController(query);
        var delivery = await poll.Poll(poll.Request.Query["device_id"], poll.Request.Query["deviceid"]);
        var result = await CreateController(query).Result(null);
        if (status == 403)
        {
            Assert.Equal(status, Assert.IsType<StatusCodeResult>(delivery).StatusCode);
            Assert.Equal(status, Assert.IsType<StatusCodeResult>(result).StatusCode);
        }
        else
        {
            AssertError(delivery, status, "Identificador de equipamento invalido.");
            AssertError(result, status, "Identificador Push invalido.");
        }

        Assert.Equal("no-store", poll.Response.Headers.CacheControl.ToString());
        Assert.False(poll.Response.Headers.ContainsKey(CommandHeader));
        await AssertUnchangedAsync(command);
    }

    [Fact]
    public async Task Result_UnknownBoundCommandReturnsConflictWithoutCreatingAnEvent()
    {
        var id = Guid.NewGuid();
        var controller = CreateController($"?command_id={id}");
        var conflict = Assert.IsType<ConflictObjectResult>(await controller.Result(id));
        Assert.Equal(409, conflict.StatusCode);
        Assert.Empty(await _database.Context.PushCommands.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("?command_id=invalid", "Identificador Push invalido.")]
    [InlineData("?command_id=1&command_id=2", "Identificador Push invalido.")]
    [InlineData("?command_id=00000000-0000-0000-0000-000000000001", "Identificador Push invalido.")]
    [InlineData("?status=queued", "Status ou chave idempotente invalida.")]
    [InlineData("?idempotency_key=other", "Status ou chave idempotente invalida.")]
    public async Task Result_InvalidIdentifiersStatusOrKeyCannotCreateStandaloneEvent(string query, string message)
    {
        var controller = CreateController(query);
        controller.Request.Headers["Idempotency-Key"] = "synthetic-event";
        AssertError(await controller.Result(null), 400, message);
        Assert.Empty(await _database.Context.PushCommands.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("Queue", "Nao foi possivel enfileirar o comando push.")]
    [InlineData("Clear", "Nao foi possivel limpar a fila de push.")]
    [InlineData("Purge", "Nao foi possivel expurgar a fila de push.")]
    public async Task ManualWriteFailure_RedirectsWithDangerAndPreservesHistory(string action, string message)
    {
        var command = await SeedAsync(PushCommandStatuses.Completed, "{}");
        await MakeFixtureReadOnlyAsync();
        var controller = CreateController();
        var result = action switch
        {
            "Queue" => await controller.Queue(new PushQueueCommandViewModel { DeviceId = "device-1" }),
            "Clear" => await controller.Clear(HighImpactOperationGuard.ConfirmClearPushQueue),
            "Purge" => await controller.Purge(30, HighImpactOperationGuard.ConfirmPurgePushQueue),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        AssertIndexRedirect(result);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Equal(message, controller.TempData["StatusMessage"]);
        await AssertUnchangedAsync(command);
    }

    [Fact]
    public async Task IngressWriteFailure_ReturnsSafeErrorsWithoutDeliveringOrStoring()
    {
        var command = await SeedAsync();
        await MakeFixtureReadOnlyAsync();
        var poll = CreateController();
        AssertError(await poll.Poll(null, null), 500, "Nao foi possivel consultar a fila push.");
        Assert.False(poll.Response.Headers.ContainsKey(CommandHeader));
        AssertError(await CreateController().Result(null), 500, "Nao foi possivel persistir o resultado push.");
        await AssertUnchangedAsync(command);
    }

    private static T Model<T>(IActionResult result) => Assert.IsType<T>(Assert.IsType<ViewResult>(result).Model);

    private static void AssertIndexRedirect(IActionResult result) =>
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);

    private static void AssertError(IActionResult result, int status, string message)
    {
        var error = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(JsonSerializer.Serialize(new { error = message }), JsonSerializer.Serialize(error.Value));
    }

    private Task MakeFixtureReadOnlyAsync() =>
        _database.Context.Database.ExecuteSqlRawAsync("PRAGMA query_only = ON", TestContext.Current.CancellationToken);

    private Task<PushCommandLocal> SingleStoredAsync() =>
        _database.Context.PushCommands.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);

    private async Task AssertUnchangedAsync(PushCommandLocal original)
    {
        var stored = await SingleStoredAsync();
        Assert.Equal(original.CommandId, stored.CommandId);
        Assert.Equal(original.Status, stored.Status);
        Assert.Equal(original.DeviceId, stored.DeviceId);
        Assert.Equal(original.RawJson, stored.RawJson);
        Assert.Equal(original.Payload, stored.Payload);
        Assert.Null(stored.UpdatedAt);
    }

    private async Task<PushCommandLocal> SeedAsync(
        string status = PushCommandStatuses.Queued, string raw = QueueMarker,
        string device = "device-1", string payload = "{\"actions\":[]}")
    {
        var created = DateTime.UtcNow.AddDays(-40);
        var command = new PushCommandLocal
        {
            CommandId = Guid.NewGuid(),
            CommandType = "custom",
            DeviceId = device,
            Payload = payload,
            RawJson = raw,
            Status = status,
            ReceivedAt = created,
            CreatedAt = created
        };
        _database.Context.PushCommands.Add(command);
        await _database.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        _database.Context.ChangeTracker.Clear();
        return command;
    }

    private PushCenterController CreateController(string query = "", CallbackSecurityOptions? security = null)
    {
        var context = new DefaultHttpContext { Session = new TestSession() };
        var forms = new Integracao.ControlID.PoC.Services.Security.DeviceFormContext();
        Assert.True(forms.ValidateAdditionalData(context, forms.GetAdditionalData(context)));
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.QueryString = new QueryString(query);
        context.Request.Body = new MemoryStream("{}"u8.ToArray());
        var options = Microsoft.Extensions.Options.Options.Create(security ?? new CallbackSecurityOptions());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Push:Origins:0:RemoteIp"] = "127.0.0.1",
            ["Push:Origins:0:DeviceId"] = "device-1"
        }).Build();
        var repository = new PushCommandRepository(_database.Context, NullLogger<PushCommandRepository>.Instance);
        return new PushCenterController(
            new PushCommandWorkflowService(repository, NullLogger<PushCommandWorkflowService>.Instance),
            new CallbackSecurityEvaluator(options),
            new CallbackSignatureValidator(options, NullLogger<CallbackSignatureValidator>.Instance),
            new CallbackRequestBodyReader(options),
            new PushIdempotencyKeyResolver(),
            NullLogger<PushCenterController>.Instance,
            configuration)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            TempData = new TempDataDictionary(context, new DictionaryTempDataProvider())
        };
    }
}
