using System.Data;
using System.Security.Claims;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Privacy;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.GuardianApi;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Auth;
using Integracao.ControlID.PoC.ViewModels.Privacy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public sealed class AuthPrivacyBoundaryTests
{
    [Fact]
    public async Task Register_AdministratorClaimCannotBootstrapEmptyProductionDatabase()
    {
        using var db = new SqliteTestDatabase();
        var device = new DeviceScenario();
        using var handler = device.Handler;
        using var controller = CreateController(db, device);
        device.Context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, AppSecurityRoles.Administrator)], "fixture"));

        Assert.IsType<ViewResult>(await controller.Register());
        var result = await controller.Register(new RegisterViewModel
        {
            Username = "fixture-admin",
            Name = "Fixture",
            Email = "fixture@example.invalid",
            Password = new string('z', 18)
        }, TestContext.Current.CancellationToken);

        Assert.IsType<ForbidResult>(result);
        Assert.Empty(db.Context.Users);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Login_DestinationChangesDuringRequest_DoesNotBindReplyToNewDevice()
    {
        using var db = new SqliteTestDatabase();
        var device = new DeviceScenario();
        using var handler = device.Handler;
        using var controller = CreateController(db, device);
        handler.Respond = _ =>
        {
            device.Context.Session.SetString("ControlID_DeviceAddress", "http://other.invalid");
            return (System.Net.HttpStatusCode.OK, """{"session":"fixture-reply"}""");
        };

        var result = await controller.Login(new LoginViewModel
        {
            Username = "fixture",
            Password = new string('x', 18)
        });

        Assert.IsType<ViewResult>(result);
        Assert.Equal("http://device.local/login.fcgi", Assert.Single(handler.Requests).Url);
        Assert.False(device.Api.TryGetConnection(out _, out _));
        Assert.DoesNotContain("fixture-reply", Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Logout_RequestLifetimeUnavailable_ClearsCredentialsWithoutExposingFailure(bool disposed)
    {
        using var db = new SqliteTestDatabase();
        var device = new DeviceScenario();
        using var handler = device.Handler;
        using var controller = CreateController(db, device);
        device.Context.Features.Set<IHttpRequestLifetimeFeature>(new UnavailableLifetime(disposed));

        var redirect = Assert.IsType<RedirectToActionResult>(await controller.LogoutPost());

        Assert.Equal("Home", redirect.ControllerName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.DoesNotContain("fixture-internal", Assert.IsType<string>(controller.TempData["StatusMessage"]));
        Assert.Null(device.Context.Session.GetString("ControlID_SessionString"));
        Assert.Null(device.Context.Session.GetString("ControlID_SessionDeviceOrigin"));
        Assert.Equal("http://device.local", device.Api.GetDeviceAddress());
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("missing-fixture")]
    public async Task Report_NoUsernameMatch_DoesNotIncludeUnrelatedRecords(string? identifier)
    {
        using var db = new SqliteTestDatabase();
        db.Context.Users.Add(Subject(31, "alpha", "reg-alpha"));
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = new PrivacySubjectReportService(db.Context);

        var report = await service.BuildReportAsync(identifier!, PrivacyIdentifierKind.Username,
            TestContext.Current.CancellationToken);

        Assert.False(report.IsAmbiguous);
        Assert.Empty(report.MatchedUserRefs);
        Assert.NotEmpty(report.DataCategories);
        Assert.All(report.DataCategories, category => Assert.Equal(0, category.RecordCount));
        if (string.IsNullOrWhiteSpace(identifier))
            Assert.Equal("ref:not-informed", report.IdentifierRef);
        Assert.Equal(ConnectionState.Open, db.Connection.State);
    }

    [Fact]
    public async Task Report_InferredUsername_ExcludesNumericKeyOwnedByAnotherRegistration()
    {
        using var db = new FileSqliteTestDatabase();
        using var context = db.CreateContext();
        var token = TestContext.Current.CancellationToken;
        context.Users.AddRange(Subject(31, "alpha", "reg-alpha"), Subject(32, "beta", "31"));
        context.MonitorEvents.AddRange(
            new MonitorEventLocal { EventId = new Guid(1, 0, 0, new byte[8]), UserId = "31", EventType = "fixture" },
            new MonitorEventLocal { EventId = new Guid(2, 0, 0, new byte[8]), UserId = "reg-alpha", EventType = "fixture" });
        context.AccessLogs.Add(new AccessLogLocal { UserId = 31, Event = 1, Time = DateTime.UnixEpoch });
        await context.SaveChangesAsync(token);
        var service = new PrivacySubjectReportService(context);
        var connection = context.Database.GetDbConnection();
        Assert.Equal(ConnectionState.Closed, connection.State);

        var report = await service.BuildReportAsync("  ALPHA  ", token);

        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Equal(PrivacyLogHelper.PseudonymizeIdentifier(31), Assert.Single(report.MatchedUserRefs));
        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "Logs de acesso locais").RecordCount);
        Assert.Equal(1, report.DataCategories.Single(item => item.Area == "Callbacks e monitoramento").RecordCount);

        var other = await service.BuildReportAsync("31", PrivacyIdentifierKind.Registration, token);
        Assert.Equal(PrivacyLogHelper.PseudonymizeIdentifier(32), Assert.Single(other.MatchedUserRefs));
        Assert.Equal(0, other.DataCategories.Single(item => item.Area == "Logs de acesso locais").RecordCount);
        Assert.Equal(0, other.DataCategories.Single(item => item.Area == "Callbacks e monitoramento").RecordCount);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    private static UserLocal Subject(long id, string username, string registration) => new()
    {
        Id = id,
        Username = username,
        NormalizedUsername = username.ToUpperInvariant(),
        Email = username + "@example.invalid",
        NormalizedEmail = username.ToUpperInvariant() + "@EXAMPLE.INVALID",
        Registration = registration
    };

    private static AuthController CreateController(SqliteTestDatabase db, DeviceScenario device) =>
        device.Attach(new AuthController(device.Api,
            new UserRepository(db.Context, NullLogger<UserRepository>.Instance),
            NullLogger<AuthController>.Instance, new ProductionEnvironment()));

    [Fact]
    public async Task Login_AbortedRequestDoesNotDiscloseTransportDetailsOrReplaceExistingSession()
    {
        using var db = new SqliteTestDatabase();
        var device = new DeviceScenario();
        using var handler = device.Handler;
        using var controller = CreateController(db, device);
        device.Context.Features.Set<IHttpRequestLifetimeFeature>(new InterruptedLifetime());
        var result = await controller.Login(new LoginViewModel { Username = "fixture", Password = new string('x', 18) });
        Assert.IsType<ViewResult>(result);
        Assert.DoesNotContain("fixture-internal", Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage);
        Assert.Equal("test-session", device.Api.GetSessionString());
        Assert.Empty(handler.Requests);
    }

    private sealed class InterruptedLifetime : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted
        {
            get => throw new IOException("fixture-internal");
            set => throw new NotSupportedException();
        }

        public void Abort() => throw new NotSupportedException();
    }

    private sealed class UnavailableLifetime(bool disposed) : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted
        {
            get => disposed ? throw new ObjectDisposedException("fixture-internal") : throw new InvalidOperationException("fixture-internal");
            set => throw new NotSupportedException();
        }

        public void Abort() => throw new NotSupportedException();
    }

    private sealed class ProductionEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "Tests";
        public string WebRootPath { get; set; } = string.Empty;
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
