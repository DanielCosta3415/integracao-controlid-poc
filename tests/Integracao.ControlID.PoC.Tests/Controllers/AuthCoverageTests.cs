using System.Net;
using System.Security.Claims;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.GuardianApi;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public sealed class AuthCoverageTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();
    private readonly DeviceScenario _device = new();
    private readonly RecordingAuth _auth = new();
    private readonly RecordingLog<AuthController> _log = new(Microsoft.Extensions.Logging.LogLevel.Information);
    private readonly ServiceProvider _services;
    private readonly AuthController _controller;
    private static readonly string Password = new('x', 16);

    public AuthCoverageTests()
    {
        _services = new ServiceCollection().AddSingleton<IAuthenticationService>(_auth).BuildServiceProvider();
        _device.Context.RequestServices = _services;
        _controller = _device.Attach(new AuthController(_device.Api,
            new UserRepository(_db.Context, NullLogger<UserRepository>.Instance),
            _log, new TestEnvironment()));
        _controller.Url = new StaticUrlHelper(_controller.ControllerContext);
    }

    public void Dispose()
    {
        _controller.Dispose();
        _services.Dispose();
        _device.Handler.Dispose();
        _db.Dispose();
    }

    private void Identify(string id = "1", string role = AppSecurityRoles.Operator)
    {
        _device.Context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, id),
            new Claim(ClaimTypes.Name, "fixture"),
            new Claim(ClaimTypes.Role, role)
        ], "fixture"));
    }

    private UserLocal Seed(string status = "active", long id = 1)
    {
        var user = new UserLocal
        {
            Id = id,
            Username = "fixture",
            NormalizedUsername = "FIXTURE",
            Email = "fixture@example.invalid",
            NormalizedEmail = "FIXTURE@EXAMPLE.INVALID",
            Status = status,
            Role = AppSecurityRoles.Operator,
            CreatedAt = DateTime.UtcNow,
            Salt = "fixture",
            PasswordHash = CryptoHelper.ComputeSha256Hash(Password, "fixture")
        };
        _db.Context.Users.Add(user);
        _db.Context.SaveChanges();
        _db.Context.ChangeTracker.Clear();
        return user;
    }

    private string Error(string field = "") => Assert.Single(_controller.ModelState[field]!.Errors).ErrorMessage;

    [Fact]
    public async Task LegacyNonPositiveId_LogsOnlyPseudonymousUsernameOnLogin()
    {
        var user = Seed(id: -1);
        var result = await _controller.LocalLogin(new LoginViewModel { Username = user.Username, Password = Password }, "/next");

        Assert.Equal("/next", Assert.IsType<LocalRedirectResult>(result).Url);
        var message = Assert.Single(_log.Messages);
        Assert.Contains(PrivacyLogHelper.PseudonymizeUser(user.Username), message);
        Assert.DoesNotContain(user.Username, message);
        Assert.DoesNotContain(Password, message);
    }

    [Fact]
    public void LocalPages_ReflectIdentityAndRejectExternalReturnAddress()
    {
        Assert.IsType<ViewResult>(_controller.AccessDenied());
        Assert.Empty(DeviceScenario.Model<ChangePasswordViewModel>(_controller.ChangePassword()).Username);
        DeviceScenario.Model<LoginViewModel>(_controller.LocalLogin("https://outside.invalid/"));
        Assert.Equal("/Home/Index", _controller.ViewData["ReturnUrl"]);

        Identify();
        Assert.Equal("fixture", DeviceScenario.Model<ChangePasswordViewModel>(_controller.ChangePassword()).Username);
        Assert.Equal("/Auth/Status", Assert.IsType<LocalRedirectResult>(_controller.LocalLogin("/Auth/Status")).Url);
        Assert.Equal("/Home/Index", Assert.IsType<LocalRedirectResult>(_controller.LocalLogin("https://outside.invalid/")).Url);
        Assert.Null(_auth.Ticket);
        Assert.Empty(_device.Handler.Requests);
    }

    [Fact]
    public void Unresolvable_home_route_falls_back_to_site_root_for_external_return_url()
    {
        var routes = new Microsoft.AspNetCore.Routing.RouteData();
        routes.Routers.Add(new MissingRoute());
        var context = new ActionContext(_device.Context, routes, new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
        _controller.Url = new Microsoft.AspNetCore.Mvc.Routing.UrlHelper(context);
        Identify();
        var result = Assert.IsType<LocalRedirectResult>(_controller.LocalLogin("https://outside.invalid/"));
        Assert.Equal("/", result.Url);
        Assert.Empty(_device.Handler.Requests);
    }

    private sealed class MissingRoute : Microsoft.AspNetCore.Routing.IRouter
    {
        public Microsoft.AspNetCore.Routing.VirtualPathData? GetVirtualPath(Microsoft.AspNetCore.Routing.VirtualPathContext context) => null;
        public Task RouteAsync(Microsoft.AspNetCore.Routing.RouteContext context) => Task.CompletedTask;
    }

    [Fact]
    public async Task InvalidForms_PreserveInputsWithoutWritesOrAuthentication()
    {
        _controller.ModelState.AddModelError("Username", "required");
        var login = new LoginViewModel();
        var registration = new RegisterViewModel();
        var change = new ChangePasswordViewModel();

        Assert.Same(login, DeviceScenario.Model<LoginViewModel>(await _controller.LocalLogin(login, "/next")));
        Assert.Equal("/next", _controller.ViewData["ReturnUrl"]);
        Assert.Same(login, DeviceScenario.Model<LoginViewModel>(await _controller.Login(login)));
        Assert.Same(registration, DeviceScenario.Model<RegisterViewModel>(
            await _controller.Register(registration, TestContext.Current.CancellationToken)));
        Assert.Same(change, DeviceScenario.Model<ChangePasswordViewModel>(await _controller.ChangePassword(change)));
        Assert.Equal("required", Error("Username"));
        Assert.Null(_auth.Ticket);
        Assert.Empty(_db.Context.Users);
        Assert.Empty(_device.Handler.Requests);
        Assert.Equal("test-session", _device.Api.GetSessionString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalLogin_UpgradesLegacyHashAndIssuesBoundCookieWithoutChangingDevice(bool remember)
    {
        var user = Seed();
        var login = new LoginViewModel { Username = user.Email, Password = Password, RememberMe = remember };

        var result = await _controller.LocalLogin(login, "/next");

        Assert.Equal("/next", Assert.IsType<LocalRedirectResult>(result).Url);
        var ticket = Assert.IsType<AuthenticationTicket>(_auth.Ticket);
        Assert.Equal(CookieAuthenticationDefaults.AuthenticationScheme, ticket.AuthenticationScheme);
        Assert.Equal("1", ticket.Principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal(user.Username, ticket.Principal.Identity!.Name);
        Assert.Equal(user.Email, ticket.Principal.FindFirstValue(ClaimTypes.Email));
        Assert.True(ticket.Principal.IsInRole(AppSecurityRoles.Operator));
        Assert.Equal(remember, ticket.Properties.IsPersistent);
        Assert.True(ticket.Properties.AllowRefresh);
        var stored = _db.Context.Users.AsNoTracking().Single();
        Assert.True(CryptoHelper.IsPbkdf2Hash(stored.PasswordHash));
        Assert.True(CryptoHelper.VerifyPassword(Password, stored.PasswordHash));
        Assert.Empty(stored.Salt);
        var expected = new AuthenticationProperties { IssuedUtc = ticket.Properties.IssuedUtc };
        LocalAuthTicket.Bind(expected, stored);
        Assert.Equal(expected.Items["local-auth-version"], ticket.Properties.Items["local-auth-version"]);
        var deadline = ticket.Properties.IssuedUtc!.Value.AddHours(12).ToUnixTimeSeconds();
        Assert.Equal(deadline.ToString(System.Globalization.CultureInfo.InvariantCulture), ticket.Properties.Items["local-auth-deadline"]);
        Assert.Equal("test-session", _device.Api.GetSessionString());
        Assert.Empty(_device.Handler.Requests);
    }

    [Theory]
    [InlineData("missing", "active", false)]
    [InlineData("fixture", "blocked", false)]
    [InlineData("fixture", "active", true)]
    [InlineData("fixture", "active", false)]
    public async Task LocalLogin_RejectsUnknownBlockedWrongPasswordOrFailedUpgrade(string name, string status, bool wrong)
    {
        var user = Seed(status);
        if (name == user.Username && status == "active" && !wrong)
            BlockPasswordUpdate();
        var model = new LoginViewModel { Username = name, Password = wrong ? "wrong" : Password };
        Assert.Same(model, DeviceScenario.Model<LoginViewModel>(await _controller.LocalLogin(model)));
        Assert.Equal("Usuário local, e-mail ou senha inválidos.", Error());
        Assert.Null(_auth.Ticket);
        Assert.Equal(user.PasswordHash, _db.Context.Users.AsNoTracking().Single().PasswordHash);
        Assert.Equal("test-session", _device.Api.GetSessionString());
    }

    [Fact]
    public async Task LocalLogout_SignsOutCookieAndClearsEntireSessionWithoutDeviceCall()
    {
        Identify();
        _device.Context.Session.SetString("other", "fixture");
        var redirect = Assert.IsType<RedirectToActionResult>(await _controller.LocalLogout());
        Assert.Equal(nameof(AuthController.LocalLogin), redirect.ActionName);
        Assert.Equal(CookieAuthenticationDefaults.AuthenticationScheme, _auth.SignedOut);
        Assert.Empty(_device.Context.Session.Keys);
        Assert.Equal("success", _controller.TempData["StatusType"]);
        Assert.Empty(_device.Handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":\"internal-marker\"}", "Falha ao autenticar no dispositivo")]
    [InlineData(HttpStatusCode.OK, "not-json", "A resposta do dispositivo")]
    [InlineData(HttpStatusCode.OK, "{\"session\":null}", "A resposta do dispositivo")]
    [InlineData(HttpStatusCode.Accepted, "{\"session\":\"fixture-pending\"}", "A resposta do dispositivo")]
    [InlineData(HttpStatusCode.OK, "{\"session\":42}", "A resposta do dispositivo")]
    [InlineData(HttpStatusCode.OK, "{\"session\":\"first\",\"session\":\"second\"}", "A resposta do dispositivo")]
    [InlineData(HttpStatusCode.OK, "{\"session\":\"fixture\",\"error\":\"internal-marker\"}", "A resposta do dispositivo")]
    [InlineData(HttpStatusCode.OK, "{\"other\":42}", "A resposta do dispositivo")]
    [InlineData(HttpStatusCode.OK, "{\"session\":\"  \"}", "A resposta do dispositivo")]
    [InlineData(HttpStatusCode.OK, "[]", "A resposta do dispositivo")]
    [InlineData(HttpStatusCode.OK, "null", "A resposta do dispositivo")]
    [InlineData(HttpStatusCode.OK, "true", "A resposta do dispositivo")]
    public async Task Login_BadResponseKeepsBoundSession(HttpStatusCode code, string body, string prefix)
    {
        _device.Handler.EnqueueJson(body, code);
        var model = new LoginViewModel { Username = "fixture", Password = Password };
        Assert.Same(model, DeviceScenario.Model<LoginViewModel>(await _controller.Login(model)));
        Assert.StartsWith(prefix, Error());
        Assert.DoesNotContain("internal-marker", Error());
        Assert.Equal("http://device.local/login.fcgi", Assert.Single(_device.Handler.Requests).Url);
        Assert.Equal("test-session", _device.Api.GetSessionString());
        Assert.Null(_auth.Ticket);
    }

    [Fact]
    public async Task Login_unavailable_feedback_does_not_open_a_session_or_replace_the_binding()
    {
        _controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(
            _device.Context, new FeatureJourneyTests.FailFirstLoadProvider());
        _device.Handler.EnqueueJson("""{"session":"fixture-new"}""");
        var model = new LoginViewModel { Username = "fixture", Password = Password };
        Assert.Same(model, DeviceScenario.Model<LoginViewModel>(await _controller.Login(model)));
        Assert.StartsWith("Erro ao autenticar", Error());
        Assert.DoesNotContain("fixture-private-detail", Error());
        Assert.Equal("test-session", _device.Api.GetSessionString());
        Assert.Empty(_device.Handler.Requests);
    }

    [Fact]
    public async Task Login_rejects_a_response_if_the_destination_changed_during_the_request()
    {
        _device.Handler.Respond = _ =>
        {
            _device.Context.Session.SetString("ControlID_DeviceAddress", "http://other.invalid");
            return (HttpStatusCode.OK, """{"session":"fixture-new"}""");
        };
        var model = new LoginViewModel { Username = "fixture", Password = Password };
        Assert.Same(model, DeviceScenario.Model<LoginViewModel>(await _controller.Login(model)));
        Assert.Contains("verifique a conexão", Error());
        Assert.DoesNotContain("fixture-new", Error());
        Assert.False(_device.Api.TryGetConnection(out _, out _));
        Assert.Single(_device.Handler.Requests);
    }

    [Fact]
    public async Task Logout_clears_device_credentials_when_feedback_storage_fails()
    {
        _controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(
            _device.Context, new FeatureJourneyTests.FailFirstLoadProvider());
        _device.Handler.EnqueueJson("{}");
        var redirect = Assert.IsType<RedirectToActionResult>(await _controller.LogoutPost());
        Assert.Equal("Home", redirect.ControllerName);
        Assert.Equal("danger", _controller.TempData["StatusType"]);
        Assert.DoesNotContain("fixture-private-detail", Assert.IsType<string>(_controller.TempData["StatusMessage"]));
        Assert.Empty(_device.Api.GetSessionString());
        Assert.False(_device.Api.TryGetConnection(out _, out _));
        Assert.Single(_device.Handler.Requests);
    }

    [Fact]
    public async Task StatusAndLogout_RejectSessionBoundToDifferentDevice()
    {
        var active = DeviceScenario.Model<AuthStatusViewModel>(_controller.Status());
        Assert.True(active.IsAuthenticated);
        Assert.Equal("test-session", active.SessionString);
        Assert.Equal("test...sion", active.MaskedSessionString);

        _device.Context.Session.SetString("ControlID_DeviceAddress", "http://other.invalid");
        var inactive = DeviceScenario.Model<AuthStatusViewModel>(_controller.Status());
        Assert.False(inactive.IsAuthenticated);
        Assert.Equal("http://other.invalid", inactive.DeviceAddress);
        Assert.Equal(string.Empty, inactive.SessionString);
        var redirect = Assert.IsType<RedirectToActionResult>(await _controller.LogoutPost());
        Assert.Equal("Home", redirect.ControllerName);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("warning", _controller.TempData["StatusType"]);
        Assert.Empty(_device.Handler.Requests);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.OK, "success", "{ }")]
    [InlineData(true, HttpStatusCode.OK, "success", "")]
    [InlineData(false, HttpStatusCode.OK, "danger", "{\"detail\":\"internal-marker\"}")]
    [InlineData(true, HttpStatusCode.OK, "danger", "[]")]
    [InlineData(true, HttpStatusCode.Forbidden, "danger", "{\"detail\":\"internal-marker\"}")]
    public async Task Logout_ClearsOnlyDeviceCredentialsEvenOnRejection(bool post, HttpStatusCode code, string type, string body)
    {
        Identify();
        _device.Context.Request.Headers["Sec-Fetch-Site"] = "same-origin";
        _device.Handler.EnqueueJson(body, code);
        var result = post ? await _controller.LogoutPost() : await _controller.Logout();
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Home", redirect.ControllerName);
        Assert.Equal("Index", redirect.ActionName);
        var request = Assert.Single(_device.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("http://device.local/logout.fcgi?session=test-session", request.Url);
        Assert.Equal(type, _controller.TempData["StatusType"]);
        Assert.DoesNotContain("internal-marker", Assert.IsType<string>(_controller.TempData["StatusMessage"]));
        Assert.Null(_device.Context.Session.GetString("ControlID_SessionString"));
        Assert.Null(_device.Context.Session.GetString("ControlID_SessionDeviceOrigin"));
        Assert.Equal("http://device.local", _device.Api.GetDeviceAddress());
        Assert.Null(_auth.SignedOut);
    }

    private static RegisterViewModel Registration() => new()
    {
        Name = "Synthetic Operator",
        Username = "second",
        Email = "second@example.invalid",
        Password = Password,
        ConfirmPassword = Password
    };

    [Fact]
    public async Task Development_without_identity_allows_only_the_first_registration()
    {
        _device.Context.User = new ClaimsPrincipal();
        Assert.Null(_device.Context.User.Identity);
        Assert.Empty(DeviceScenario.Model<ChangePasswordViewModel>(_controller.ChangePassword()).Username);
        DeviceScenario.Model<RegisterViewModel>(await _controller.Register());

        var result = await _controller.Register(Registration(), TestContext.Current.CancellationToken);

        Assert.Equal(nameof(AuthController.LocalLogin), Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.IsType<ForbidResult>(await _controller.Register());
        var next = Registration();
        next.Username = "another";
        next.Email = "another@example.invalid";
        Assert.IsType<ForbidResult>(await _controller.Register(next, TestContext.Current.CancellationToken));
        var admin = Assert.Single(_db.Context.Users.AsNoTracking());
        Assert.Equal(AppSecurityRoles.Administrator, admin.Role);
        Assert.Equal("second", admin.Username);
        Assert.Null(_auth.Ticket);
    }

    [Fact]
    public async Task Register_OperatorCannotAddAccounts()
    {
        Seed();
        Identify();
        Assert.IsType<ForbidResult>(await _controller.Register());
        Assert.IsType<ForbidResult>(await _controller.Register(Registration(), TestContext.Current.CancellationToken));
        Assert.Equal("fixture", _db.Context.Users.AsNoTracking().Single().Username);
    }

    [Fact]
    public async Task Register_AdministratorAddsOperatorWithHashedPassword()
    {
        Seed();
        Identify(role: AppSecurityRoles.Administrator);
        DeviceScenario.Model<RegisterViewModel>(await _controller.Register());
        var input = Registration();
        var result = await _controller.Register(input, TestContext.Current.CancellationToken);
        Assert.Equal(nameof(AuthController.LocalLogin), Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("success", _controller.TempData["StatusType"]);
        var stored = _db.Context.Users.AsNoTracking().Single(u => u.Username == input.Username);
        Assert.Equal(AppSecurityRoles.Operator, stored.Role);
        Assert.Equal("active", stored.Status);
        Assert.Equal(input.Email, stored.Email);
        Assert.True(CryptoHelper.VerifyPassword(Password, stored.PasswordHash));
        Assert.Null(_auth.Ticket);
    }

    [Theory]
    [InlineData("FIXTURE", "second@example.invalid", "Username", "identificador")]
    [InlineData("second", "FIXTURE@example.invalid", "Email", "e-mail")]
    [InlineData("second", "second@example.invalid", "", "usuário ou e-mail")]
    public async Task Register_ConflictsReturnFieldOrTransactionErrorWithoutInsert(
        string username, string email, string field, string reason)
    {
        var original = Seed();
        Identify(role: AppSecurityRoles.Administrator);
        if (field.Length == 0)
        {
            _db.Context.Database.ExecuteSqlRaw("""
                CREATE TEMP TRIGGER reject_insert BEFORE INSERT ON Users
                BEGIN SELECT RAISE(ABORT, 'fixture conflict'); END;
                """);
        }

        var model = Registration();
        model.Username = username;
        model.Email = email;
        var result = await _controller.Register(model, TestContext.Current.CancellationToken);
        Assert.Same(model, DeviceScenario.Model<RegisterViewModel>(result));
        Assert.Contains(reason, Error(field));
        Assert.Equal(original.Username, _db.Context.Users.AsNoTracking().Single().Username);
        Assert.Null(_controller.TempData["StatusType"]);
    }

    private void BlockPasswordUpdate() =>
        _db.Context.Database.ExecuteSqlRaw("""
            CREATE TEMP TRIGGER reject_update BEFORE UPDATE ON Users
            BEGIN SELECT RAISE(IGNORE); END;
            """);

    private static ChangePasswordViewModel Change(string username) => new()
    {
        Username = username,
        CurrentPassword = Password,
        NewPassword = new string('y', 16),
        ConfirmPassword = new string('y', 16)
    };

    [Theory]
    [InlineData("invalid", "fixture")]
    [InlineData("999", "fixture")]
    [InlineData("1", "other")]
    public async Task ChangePassword_ForbidsInvalidCallerOrAnotherIdentity(string id, string target)
    {
        var original = Seed();
        Identify(id);
        Assert.IsType<ForbidResult>(await _controller.ChangePassword(Change(target)));
        Assert.Equal(original.PasswordHash, _db.Context.Users.AsNoTracking().Single().PasswordHash);
        Assert.True(_controller.ModelState.IsValid);
    }

    [Theory]
    [InlineData("missing", "Username", "não encontrado")]
    [InlineData("fixture", "CurrentPassword", "inválida")]
    [InlineData("fixture", "", "Não foi possível atualizar")]
    public async Task ChangePassword_ReportsFailureWithoutReplacingCredentials(string target, string field, string reason)
    {
        var original = Seed();
        Identify(role: AppSecurityRoles.Administrator);
        var model = Change(target);
        if (field == "CurrentPassword")
            model.CurrentPassword = "wrong";
        if (field.Length == 0)
            BlockPasswordUpdate();

        Assert.Same(model, DeviceScenario.Model<ChangePasswordViewModel>(await _controller.ChangePassword(model)));
        Assert.Contains(reason, Error(field));
        var stored = _db.Context.Users.AsNoTracking().Single();
        Assert.Equal(original.PasswordHash, stored.PasswordHash);
        Assert.Equal(original.Salt, stored.Salt);
        Assert.Null(stored.UpdatedAt);
    }

    private sealed class RecordingAuth : IAuthenticationService
    {
        public AuthenticationTicket? Ticket { get; private set; }
        public string? SignedOut { get; private set; }

        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
        {
            Ticket = new AuthenticationTicket(principal, properties, scheme!);
            return Task.CompletedTask;
        }

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
        {
            SignedOut = scheme;
            return Task.CompletedTask;
        }

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) => throw new NotSupportedException();
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
