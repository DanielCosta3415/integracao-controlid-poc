using System.Globalization;
using System.Security.Claims;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.FileProviders;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class AuthControllerTests
{
    private const string SessionDeviceAddressKey = "ControlID_DeviceAddress";
    private const string SessionSessionStringKey = "ControlID_SessionString";

    [Theory]
    [InlineData("Development", true)]
    [InlineData("Production", false)]
    public async Task Registration_AllowsAnonymousBootstrapOnlyInDevelopment(string environment, bool expected)
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database, new RecordingHttpMessageHandler(), environment);

        if (expected)
            Assert.IsType<ViewResult>(await controller.Register());
        else
            Assert.IsType<ForbidResult>(await controller.Register());

        var result = await controller.Register(new RegisterViewModel
        {
            Name = "Synthetic User",
            Username = "fixture-admin",
            Email = "fixture@example.invalid",
            Password = new string('x', 16)
        }, TestContext.Current.CancellationToken);

        if (expected)
            Assert.IsType<RedirectToActionResult>(result);
        else
            Assert.IsType<ForbidResult>(result);

        Assert.Equal(expected ? 1 : 0, database.Context.Users.Count());
    }

    [Fact]
    public async Task ChangePassword_UsesAuthenticatedIdWhenUsernameCollidesWithLegacyEmail()
    {
        using var database = new SqliteTestDatabase();
        const string shared = "shared@example.invalid";
        var current = new string('x', 16);
        var replacement = new string('y', 16);
        var originalHash = CryptoHelper.HashPassword(current);
        var other = new UserLocal
        {
            Username = "first",
            NormalizedUsername = "FIRST",
            Email = shared,
            NormalizedEmail = shared.ToUpperInvariant(),
            PasswordHash = originalHash,
            Status = "active"
        };
        var caller = new UserLocal
        {
            Username = shared,
            NormalizedUsername = shared.ToUpperInvariant(),
            Email = "caller@example.invalid",
            NormalizedEmail = "CALLER@EXAMPLE.INVALID",
            PasswordHash = originalHash,
            Status = "active"
        };
        database.Context.Users.AddRange(other, caller);
        await database.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var controller = CreateController(database, new RecordingHttpMessageHandler());
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, caller.Id.ToString(CultureInfo.InvariantCulture)),
                new Claim(ClaimTypes.Name, caller.Username),
                new Claim(ClaimTypes.Role, AppSecurityRoles.Operator)
            ], "fixture"));

        var result = await controller.ChangePassword(new ChangePasswordViewModel
        {
            Username = shared,
            CurrentPassword = current,
            NewPassword = replacement,
            ConfirmPassword = replacement
        });

        Assert.IsType<RedirectToActionResult>(result);
        var repository = new UserRepository(database.Context, NullLogger<UserRepository>.Instance);
        Assert.Equal(originalHash, (await repository.GetUserByIdAsync(other.Id))!.PasswordHash);
        var updated = (await repository.GetUserByIdAsync(caller.Id))!;
        Assert.True(CryptoHelper.VerifyPassword(replacement, updated.PasswordHash, updated.Salt));
    }

    [Fact]
    public async Task Login_WithoutConnectedDeviceBlocksBeforeOfficialCall()
    {
        using var database = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler();
        var controller = CreateController(database, handler);

        var result = await controller.Login(new LoginViewModel
        {
            Username = "operator",
            Password = "<senha>"
        });

        Assert.IsType<ViewResult>(result);
        Assert.Empty(handler.Requests);
        Assert.False(controller.HttpContext.Session.TryGetValue(SessionSessionStringKey, out _));
        Assert.Contains(
            controller.ModelState[string.Empty]!.Errors,
            error => error.ErrorMessage.Contains("Nenhum dispositivo conectado", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Login_WhenDeviceResponseDoesNotContainSessionKeepsUserOnLogin()
    {
        using var database = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueJson("{}");
        var controller = CreateController(database, handler);
        controller.HttpContext.Session.SetString(SessionDeviceAddressKey, "http://device.local");
        controller.HttpContext.Session.SetString(SessionSessionStringKey, "existing-session");

        var result = await controller.Login(new LoginViewModel
        {
            Username = "operator",
            Password = "<senha>"
        });

        Assert.IsType<ViewResult>(result);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Contains("/login.fcgi", request.Url, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("existing-session", controller.HttpContext.Session.GetString(SessionSessionStringKey));
        Assert.Contains(
            controller.ModelState[string.Empty]!.Errors,
            error => error.ErrorMessage.Contains("sess", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Login_GetPreservesExistingDeviceSession()
    {
        using var database = new SqliteTestDatabase();
        var controller = CreateController(database, new RecordingHttpMessageHandler());
        controller.HttpContext.Session.SetString(SessionSessionStringKey, "existing-session");

        var result = controller.Login();

        Assert.IsType<ViewResult>(result);
        Assert.Equal("existing-session", controller.HttpContext.Session.GetString(SessionSessionStringKey));
    }

    [Fact]
    public async Task Login_SuccessReplacesExistingDeviceSession()
    {
        using var database = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueJson("{\"session\":\"new-session\"}");
        var controller = CreateController(database, handler);
        controller.HttpContext.Session.SetString(SessionDeviceAddressKey, "http://device.local");
        controller.HttpContext.Session.SetString(SessionSessionStringKey, "existing-session");

        var result = await controller.Login(new LoginViewModel
        {
            Username = "operator",
            Password = "<senha>"
        });

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("new-session", controller.HttpContext.Session.GetString(SessionSessionStringKey));
    }

    [Fact]
    public async Task Logout_GetFromCrossSiteNavigationRequiresInterfaceConfirmation()
    {
        using var database = new SqliteTestDatabase();
        var handler = new RecordingHttpMessageHandler();
        var controller = CreateController(database, handler);
        controller.HttpContext.Session.SetString(SessionDeviceAddressKey, "http://device.local");
        controller.HttpContext.Session.SetString(SessionSessionStringKey, "official-session");
        controller.HttpContext.Request.Headers["Sec-Fetch-Site"] = "cross-site";

        var result = await controller.Logout();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AuthController.Status), redirect.ActionName);
        Assert.Empty(handler.Requests);
        Assert.Equal("official-session", controller.HttpContext.Session.GetString(SessionSessionStringKey));
        Assert.Equal("warning", controller.TempData["StatusType"]);
    }

    private static AuthController CreateController(SqliteTestDatabase database, RecordingHttpMessageHandler handler,
        string environment = "Development")
    {
        var httpContext = CreateHttpContext();

        return new AuthController(
            OfficialApiTestFactory.Create(httpContext, handler),
            new UserRepository(database.Context, NullLogger<UserRepository>.Instance),
            NullLogger<AuthController>.Instance,
            new TestWebHostEnvironment { EnvironmentName = environment })
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            },
            TempData = new TempDataDictionary(httpContext, new DictionaryTempDataProvider())
        };
    }

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = string.Empty;
        public string ApplicationName { get; set; } = string.Empty;
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static DefaultHttpContext CreateHttpContext()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<ISessionFeature>(new TestSessionFeature());
        return httpContext;
    }
}
