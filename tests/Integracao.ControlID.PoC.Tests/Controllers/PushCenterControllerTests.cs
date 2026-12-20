using System.Net;
using System.Text;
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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class PushCenterControllerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Poll_without_path_rejects_missing_credentials_before_reserving(bool requireSignature)
    {
        using var database = new SqliteTestDatabase();
        var queued = await CreateWorkflowService(database).QueueAsync(new PushQueueCommandViewModel { DeviceId = "device-1" });
        using var controller = CreateController(database, options =>
        {
            options.SharedKey = Guid.NewGuid().ToString("N");
            if (requireSignature)
                options.RequireSignedRequests = true;
            else
                options.RequireSharedKey = true;
        }, bindOrigin: true);
        controller.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.Path = null!;

        var rejection = Assert.IsType<ObjectResult>(await controller.Poll(null, null));

        Assert.Equal(401, rejection.StatusCode);
        Assert.False(controller.Response.Headers.ContainsKey("X-ControlID-Command-Id"));
        var stored = await CreateRepository(database).GetPushCommandByIdAsync(queued.Command!.CommandId);
        Assert.Equal(PushCommandStatuses.Queued, stored!.Status);
    }

    [Fact]
    public async Task Queue_RejectsInvalidJsonPayload()
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database);

        var result = await controller.Queue(new PushQueueCommandViewModel
        {
            DeviceId = "device-1",
            CommandType = "custom",
            Payload = "{invalid-json"
        });

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.Equal("Informe um JSON válido antes de enfileirar o comando.",
            Assert.IsType<PushEventListViewModel>(view.Model).ErrorMessage);
        Assert.Empty(await CreateRepository(database).GetAllPushCommandsAsync());
    }

    [Fact]
    public async Task Queue_PersistsValidCommandAsQueued()
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database);

        var result = await controller.Queue(new PushQueueCommandViewModel
        {
            DeviceId = "device-1",
            CommandType = "custom",
            Payload = "{\"actions\":[]}"
        });

        Assert.IsType<RedirectToActionResult>(result);
        var command = Assert.Single(await CreateRepository(database).GetAllPushCommandsAsync());
        Assert.Equal(PushCommandStatuses.Queued, command.Status);
        Assert.Equal("device-1", command.DeviceId);
        Assert.Equal("{\"actions\":[]}", command.Payload);
        Assert.Equal("push-queue:v2", command.RawJson);
        database.Context.ChangeTracker.Clear();
        var repeat = await controller.Queue(new PushQueueCommandViewModel { DeviceId = "other" });
        Assert.IsType<ConflictObjectResult>(repeat);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.Equal(command.CommandId, Assert.Single(await CreateRepository(database).GetAllPushCommandsAsync()).CommandId);
    }

    [Fact]
    public async Task Poll_BindsIdentitylessLegacyOriginAndLeavesReceiptUncertain()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);
        var commandId = Guid.NewGuid();
        await repository.AddPushCommandAsync(new PushCommandLocal
        {
            CommandId = commandId,
            CommandType = "custom",
            DeviceId = "device-1",
            Payload = "{\"open\":true}",
            RawJson = "push-queue:v2",
            Status = PushCommandStatuses.Queued,
            CreatedAt = DateTime.UtcNow.AddMinutes(-1)
        });
        var controller = CreateController(database, bindOrigin: true);

        var result = await controller.Poll(null, null);

        var content = Assert.IsType<ContentResult>(result);
        Assert.Equal("application/json; charset=utf-8", content.ContentType);
        Assert.Equal("{\"open\":true}", content.Content);

        var updated = await repository.GetPushCommandByIdAsync(commandId);
        Assert.NotNull(updated);
        Assert.Equal(PushCommandStatuses.DeliveryUncertain, updated.Status);
        Assert.Equal(commandId.ToString(), controller.Response.Headers["X-ControlID-Command-Id"].ToString());
        Assert.IsType<OkObjectResult>(await controller.Poll(null, null));
    }

    [Fact]
    public async Task Poll_WithoutBoundOriginDoesNotConsumeQueue()
    {
        using var database = new SqliteTestDatabase();
        var queued = await CreateWorkflowService(database).QueueAsync(new PushQueueCommandViewModel { DeviceId = "device-1" });
        var controller = CreateController(database);
        controller.Request.QueryString = new QueryString("?deviceid=device-1");

        Assert.IsType<OkObjectResult>(await controller.Poll(null, "device-1"));
        Assert.Equal(PushCommandStatuses.Queued, (await CreateRepository(database).GetPushCommandByIdAsync(queued.Command!.CommandId))!.Status);
    }

    [Theory]
    [InlineData("127.0.0.1", "device-2")]
    [InlineData("127.0.0.2", "device-1")]
    public async Task Poll_AmbiguousOriginConfigurationDoesNotConsumeQueue(string remoteIp, string deviceId)
    {
        using var database = new SqliteTestDatabase();
        var queued = await CreateWorkflowService(database).QueueAsync(new PushQueueCommandViewModel { DeviceId = "device-1" });
        var controller = CreateController(database, bindOrigin: true, additionalOrigin: (remoteIp, deviceId));

        Assert.IsType<OkObjectResult>(await controller.Poll(null, null));
        Assert.Equal(PushCommandStatuses.Queued, (await CreateRepository(database).GetPushCommandByIdAsync(queued.Command!.CommandId))!.Status);
    }

    [Fact]
    public async Task Result_OnlyConfirmsCorrelatedCommandFromBoundOrigin()
    {
        using var database = new SqliteTestDatabase();
        var queued = await CreateWorkflowService(database).QueueAsync(new PushQueueCommandViewModel { DeviceId = "device-1" });
        var id = queued.Command!.CommandId;
        var bound = CreateController(database, bindOrigin: true);
        var unbound = CreateController(database);
        Assert.IsType<ContentResult>(await bound.Poll(null, null));

        unbound.Request.QueryString = new QueryString($"?command_id={id}&device_id=device-1");
        unbound.Request.Body = new MemoryStream("{}"u8.ToArray());
        Assert.IsType<ConflictObjectResult>(await unbound.Result(id));

        bound.Request.QueryString = new QueryString($"?command_id={id}&deviceid=device-1");
        bound.Request.Body = new MemoryStream("{}"u8.ToArray());
        Assert.IsType<OkResult>(await bound.Result(id));
        Assert.Equal(PushCommandStatuses.Completed, (await CreateRepository(database).GetPushCommandByIdAsync(id))!.Status);
    }

    [Fact]
    public async Task Poll_returns_an_empty_object_for_a_blank_legacy_payload_without_redelivery()
    {
        using var database = new SqliteTestDatabase();
        var command = CreateCommand("custom", "device-1", PushCommandStatuses.Queued);
        command.RawJson = PushCommandStatuses.QueueOrigin;
        command.Payload = " ";
        await CreateRepository(database).AddPushCommandAsync(command);
        var log = new RecordingLog<PushCenterController>(LogLevel.Information);
        var controller = CreateController(database, bindOrigin: true, logger: log);
        var response = Assert.IsType<ContentResult>(await controller.Poll(null, null));
        Assert.Equal("{}", response.Content);
        Assert.Contains("PayloadBytes 2.", Assert.Single(log.Messages));
        Assert.Equal(command.CommandId.ToString(), controller.Response.Headers["X-ControlID-Command-Id"].ToString());
        Assert.IsType<OkObjectResult>(await CreateController(database, bindOrigin: true).Poll(null, null));
    }

    [Fact]
    public async Task Standalone_result_without_origin_or_claim_does_not_assume_a_device()
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database);
        controller.Request.Body = new MemoryStream("{}"u8.ToArray());
        Assert.IsType<OkResult>(await controller.Result(null));
        var command = Assert.Single(await CreateRepository(database).GetAllPushCommandsAsync());
        Assert.Equal("result", command.CommandType);
        Assert.Empty(command.DeviceId);
        Assert.Empty(command.UserId);
        Assert.Equal(PushCommandStatuses.Completed, command.Status);
    }

    [Fact]
    public async Task Result_CreatesCompletedRecordWhenCommandIdIsMissing()
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database);
        controller.ControllerContext.HttpContext.Request.QueryString = new QueryString("?device_id=device-1&user_id=101");
        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"ok\":true}"));

        var result = await controller.Result(null);

        Assert.IsType<OkResult>(result);
        var command = Assert.Single(await CreateRepository(database).GetAllPushCommandsAsync());
        Assert.Equal("result", command.CommandType);
        Assert.Equal("completed", command.Status);
        Assert.Equal("device-1", command.DeviceId);
        Assert.Equal("101", command.UserId);
        Assert.Equal("{\"ok\":true}", command.Payload);
        Assert.Empty(command.RawJson);
    }

    [Fact]
    public async Task Result_IdempotentRetryKeepsFirstStandaloneResult()
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database, bindOrigin: true);
        controller.ControllerContext.HttpContext.Request.Headers["Idempotency-Key"] = "result-key-1";
        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"ok\":true}"));

        Assert.IsType<OkResult>(await controller.Result(null));

        controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"ok\":true}"));
        Assert.IsType<OkResult>(await controller.Result(null));

        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"ok\":false}"));
        Assert.IsType<ConflictObjectResult>(await controller.Result(null));

        var command = Assert.Single(await CreateRepository(database).GetAllPushCommandsAsync());
        Assert.Equal("result", command.CommandType);
        Assert.Equal("{\"ok\":true}", command.Payload);
        Assert.Null(command.UpdatedAt);
    }

    [Fact]
    public async Task Result_RejectsOversizedBodyWhenContentLengthIsMissing()
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database, options => options.MaxBodyBytes = 8);
        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("0123456789"));

        var result = await controller.Result(null);

        var status = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status.StatusCode);
        Assert.Empty(await CreateRepository(database).GetAllPushCommandsAsync());
    }

    [Fact]
    public async Task Clear_KeepsCommandsWhenConfirmationIsInvalid()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);
        await repository.AddPushCommandAsync(new PushCommandLocal
        {
            CommandId = Guid.NewGuid(),
            CommandType = "custom",
            DeviceId = "device-1",
            Payload = "{\"open\":true}",
            RawJson = "{\"open\":true}",
            Status = "pending"
        });
        var controller = CreateController(database);

        var result = await controller.Clear("wrong");

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Single(await repository.GetAllPushCommandsAsync());
    }

    [Fact]
    public async Task Clear_DeletesCommandsWhenConfirmationIsValid()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);
        await repository.AddPushCommandAsync(new PushCommandLocal
        {
            CommandId = Guid.NewGuid(),
            CommandType = "custom",
            DeviceId = "device-1",
            Payload = "{\"open\":true}",
            RawJson = "{\"open\":true}",
            Status = "pending"
        });
        var controller = CreateController(database);

        var result = await controller.Clear(HighImpactOperationGuard.ConfirmClearPushQueue);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Empty(await repository.GetAllPushCommandsAsync());
    }

    [Fact]
    public async Task Purge_KeepsCommandsWhenConfirmationIsInvalid()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);
        var command = await repository.AddPushCommandAsync(CreateCommand("custom", "device-1", "pending"));
        command.ReceivedAt = DateTime.UtcNow.AddDays(-40);
        await repository.UpdatePushCommandAsync(command);
        var controller = CreateController(database);

        var result = await controller.Purge(30, "wrong");

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Single(await repository.GetAllPushCommandsAsync());
    }

    [Fact]
    public async Task Purge_DeletesOnlyCommandsOlderThanRetentionWindow()
    {
        using var database = new SqliteTestDatabase();
        var repository = CreateRepository(database);
        var oldCommand = await repository.AddPushCommandAsync(CreateCommand("old", "device-1", "completed"));
        oldCommand.ReceivedAt = DateTime.UtcNow.AddDays(-40);
        await repository.UpdatePushCommandAsync(oldCommand);
        await repository.AddPushCommandAsync(CreateCommand("new", "device-1", "completed"));
        var controller = CreateController(database);

        var result = await controller.Purge(30, HighImpactOperationGuard.ConfirmPurgePushQueue);

        Assert.IsType<RedirectToActionResult>(result);
        var remaining = await repository.GetAllPushCommandsAsync();
        var item = Assert.Single(remaining);
        Assert.NotEqual(oldCommand.CommandId, item.CommandId);
    }

    private static PushCenterController CreateController(
        SqliteTestDatabase database,
        Action<CallbackSecurityOptions>? configure = null,
        bool bindOrigin = false,
        (string RemoteIp, string DeviceId)? additionalOrigin = null,
        ILogger<PushCenterController>? logger = null)
    {
        var options = new CallbackSecurityOptions();
        configure?.Invoke(options);

        var httpContext = new DefaultHttpContext { Session = new TestSession() };
        var forms = new Integracao.ControlID.PoC.Services.Security.DeviceFormContext();
        Assert.True(forms.ValidateAdditionalData(httpContext, forms.GetAdditionalData(httpContext)));
        httpContext.Connection.RemoteIpAddress = IPAddress.Loopback;

        var originSettings = new Dictionary<string, string?>();
        if (bindOrigin)
        {
            originSettings["Push:Origins:0:RemoteIp"] = "127.0.0.1";
            originSettings["Push:Origins:0:DeviceId"] = "device-1";
        }

        if (additionalOrigin is { } extra)
        {
            originSettings["Push:Origins:1:RemoteIp"] = extra.RemoteIp;
            originSettings["Push:Origins:1:DeviceId"] = extra.DeviceId;
        }

        return new PushCenterController(
            CreateWorkflowService(database),
            new CallbackSecurityEvaluator(Microsoft.Extensions.Options.Options.Create(options)),
            new CallbackSignatureValidator(Microsoft.Extensions.Options.Options.Create(options), NullLogger<CallbackSignatureValidator>.Instance),
            new CallbackRequestBodyReader(Microsoft.Extensions.Options.Options.Create(options)),
            new PushIdempotencyKeyResolver(),
            logger ?? NullLogger<PushCenterController>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(originSettings).Build())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            },
            TempData = new TempDataDictionary(httpContext, new DictionaryTempDataProvider())
        };
    }

    private static PushCommandRepository CreateRepository(SqliteTestDatabase database)
    {
        return new PushCommandRepository(database.Context, NullLogger<PushCommandRepository>.Instance);
    }

    private static PushCommandWorkflowService CreateWorkflowService(SqliteTestDatabase database)
    {
        return new PushCommandWorkflowService(
            CreateRepository(database),
            NullLogger<PushCommandWorkflowService>.Instance);
    }

    private static PushCommandLocal CreateCommand(string type, string deviceId, string status)
    {
        return new PushCommandLocal
        {
            CommandId = Guid.NewGuid(),
            CommandType = type,
            DeviceId = deviceId,
            UserId = string.Empty,
            Payload = "{\"type\":\"" + type + "\"}",
            RawJson = "{\"type\":\"" + type + "\"}",
            Status = status,
            CreatedAt = DateTime.UtcNow
        };
    }
}
