using System.Net;
using System.Text;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Callbacks;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Push;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class PushControllerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Receive_without_path_still_requires_configured_credentials(bool requireSignature)
    {
        using var database = new SqliteTestDatabase();
        using var controller = CreateController(database, options =>
        {
            options.SharedKey = Guid.NewGuid().ToString("N");
            if (requireSignature)
                options.RequireSignedRequests = true;
            else
                options.RequireSharedKey = true;
        });
        controller.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.Path = null!;
        using var body = new MemoryStream("{}"u8.ToArray());
        controller.Request.Body = body;

        var rejection = Assert.IsType<ObjectResult>(await controller.Receive());

        Assert.Equal(401, rejection.StatusCode);
        Assert.Empty(await CreateRepository(database).GetAllPushCommandsAsync());
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("42")]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("null")]
    public async Task Receive_PersistsNonObjectAsOpaqueEvent(string body)
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database);
        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));

        var result = await controller.Receive();

        Assert.IsType<OkObjectResult>(result);
        var command = Assert.Single(await CreateRepository(database).GetAllPushCommandsAsync());
        Assert.Equal("legacy_push_event", command.CommandType);
        Assert.Equal("received", command.Status);
        Assert.Equal(body, command.Payload);
        Assert.Empty(command.RawJson);
    }

    [Fact]
    public async Task Receive_UsesIdempotencyKeyWithoutMutatingExistingLegacyEvent()
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database);
        controller.ControllerContext.HttpContext.Request.Headers["Idempotency-Key"] = "legacy-event-key";
        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"event\":\"first\"}"));

        Assert.IsType<OkObjectResult>(await controller.Receive());

        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"event\":\"first\"}"));
        Assert.IsType<OkObjectResult>(await controller.Receive());

        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"event\":\"second\"}"));
        Assert.IsType<ConflictObjectResult>(await controller.Receive());

        var command = Assert.Single(await CreateRepository(database).GetAllPushCommandsAsync());
        Assert.Equal("first", command.CommandType);
        Assert.Equal("{\"event\":\"first\"}", command.Payload);
        Assert.Empty(command.RawJson);
        Assert.Null(command.UpdatedAt);
    }

    [Fact]
    public async Task Receive_RejectsRequestWhenSharedKeyIsMissing()
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database, options =>
        {
            options.RequireSharedKey = true;
            options.SharedKey = "expected";
        });
        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));

        var result = await controller.Receive();

        var status = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, status.StatusCode);
        Assert.Empty(await CreateRepository(database).GetAllPushCommandsAsync());
    }

    [Fact]
    public async Task Receive_RejectsOversizedBodyWhenContentLengthIsMissing()
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database, options => options.MaxBodyBytes = 8);
        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("0123456789"));

        var result = await controller.Receive();

        var status = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status.StatusCode);
        Assert.Empty(await CreateRepository(database).GetAllPushCommandsAsync());
    }

    [Fact]
    public void Legacy_navigation_preserves_command_identity()
    {
        using var database = new SqliteTestDatabase();
        using var controller = CreateController(database);
        var index = Assert.IsType<RedirectToActionResult>(controller.Index());
        Assert.Equal("PushCenter", index.ControllerName);
        Assert.Equal("Index", index.ActionName);
        Assert.IsType<NotFoundResult>(controller.Details(null));
        var id = Guid.NewGuid();
        var details = Assert.IsType<RedirectToActionResult>(controller.Details(id));
        Assert.Equal("PushCenter", details.ControllerName);
        Assert.Equal("Details", details.ActionName);
        Assert.Equal(id, details.RouteValues!["id"]);
    }

    [Fact]
    public async Task Clear_requires_explicit_confirmation_before_removing_events()
    {
        using var database = new SqliteTestDatabase();
        using var controller = CreateController(database);
        controller.Request.Body = new MemoryStream("{}"u8.ToArray());
        Assert.IsType<OkObjectResult>(await controller.Receive());
        var repo = CreateRepository(database);
        var id = Assert.Single(await repo.GetAllPushCommandsAsync()).CommandId;
        Assert.IsType<RedirectToActionResult>(await controller.Clear(""));
        Assert.Equal("warning", controller.TempData["StatusType"]);
        Assert.Equal(id, Assert.Single(await repo.GetAllPushCommandsAsync()).CommandId);
        var cleared = Assert.IsType<RedirectToActionResult>(await controller.Clear(HighImpactOperationGuard.ConfirmClearPushQueue));
        Assert.Equal("PushCenter", cleared.ControllerName);
        Assert.Equal("success", controller.TempData["StatusType"]);
        Assert.Empty(await repo.GetAllPushCommandsAsync());
    }

    [Fact]
    public async Task Invalid_event_key_and_unsigned_request_never_write()
    {
        using var database = new SqliteTestDatabase();
        using var invalid = CreateController(database);
        invalid.Request.Headers["Idempotency-Key"] = new string('a', 129);
        invalid.Request.Body = new MemoryStream("{}"u8.ToArray());
        Assert.IsType<BadRequestObjectResult>(await invalid.Receive());
        using var unsigned = CreateController(database, options =>
        {
            options.RequireSignedRequests = true;
            options.SharedKey = Guid.NewGuid().ToString("N");
        });
        unsigned.Request.Path = "/Push/Receive";
        unsigned.Request.Body = new MemoryStream("{}"u8.ToArray());
        var rejection = Assert.IsType<ObjectResult>(await unsigned.Receive());
        Assert.Equal(401, rejection.StatusCode);
        Assert.Empty(await CreateRepository(database).GetAllPushCommandsAsync());
    }

    [Fact]
    public async Task Binary_push_counts_wire_bytes_but_persists_base64()
    {
        using var database = new SqliteTestDatabase();
        var log = new RecordingLog<PushController>(LogLevel.Information);
        using var controller = CreateController(database, logger: log);
        byte[] bytes = [255, 0];
        controller.Request.ContentType = "application/octet-stream";
        controller.Request.Body = new MemoryStream(bytes);
        Assert.IsType<OkObjectResult>(await controller.Receive());
        var message = Assert.Single(log.Messages);
        Assert.Contains("BodyBytes 2.", message);
        Assert.DoesNotContain(Convert.ToBase64String(bytes), message);
        var command = Assert.Single(await CreateRepository(database).GetAllPushCommandsAsync());
        Assert.Equal(Convert.ToBase64String(bytes), command.Payload);
    }

    [Theory]
    [InlineData("", "text/plain")]
    [InlineData("fixture", "text/plain")]
    [InlineData("fixture", "application/octet-stream")]
    public async Task Read_only_storage_returns_generic_failure_without_a_partial_event(string body, string contentType)
    {
        using var database = new SqliteTestDatabase();
        await database.Context.Database.ExecuteSqlRawAsync("PRAGMA query_only = ON", TestContext.Current.CancellationToken);
        var log = new RecordingLog<PushController>(LogLevel.Error);
        using var controller = CreateController(database, logger: log);
        controller.Request.ContentType = contentType;
        controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var failure = Assert.IsType<ObjectResult>(await controller.Receive());
        Assert.Equal(500, failure.StatusCode);
        Assert.Equal("Erro ao processar evento Push", failure.Value);
        Assert.Empty(log.Exceptions);
        var message = Assert.Single(log.Messages);
        Assert.Contains($"BodyBytes {Encoding.UTF8.GetByteCount(body)}.", message);
        Assert.DoesNotContain("fixture", message);
        Assert.DoesNotContain("Zml4dHVyZQ==", message);
        Assert.Empty(await CreateRepository(database).GetAllPushCommandsAsync());
    }

    private static PushController CreateController(
        SqliteTestDatabase database,
        Action<CallbackSecurityOptions>? configure = null,
        ILogger<PushController>? logger = null)
    {
        var options = new CallbackSecurityOptions();
        configure?.Invoke(options);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Loopback;

        return new PushController(
            logger ?? NullLogger<PushController>.Instance,
            new CallbackSecurityEvaluator(Microsoft.Extensions.Options.Options.Create(options)),
            new CallbackSignatureValidator(Microsoft.Extensions.Options.Options.Create(options), NullLogger<CallbackSignatureValidator>.Instance),
            CreateWorkflowService(database),
            new CallbackRequestBodyReader(Microsoft.Extensions.Options.Options.Create(options)),
            new PushIdempotencyKeyResolver(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Push:Origins:0:RemoteIp"] = "127.0.0.1",
                ["Push:Origins:0:DeviceId"] = "device-1"
            }).Build())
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
}
