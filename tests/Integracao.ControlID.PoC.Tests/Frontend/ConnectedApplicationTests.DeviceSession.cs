extern alias ControlIdDeviceStub;

using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Stub = ControlIdDeviceStub::StubRuntimeState;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class ConnectedApplicationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Device_forms_and_login_are_ordered_before_reading_session(bool loginFirst)
    {
        using var factory = new PocWebApplicationFactory();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string login = "/login.fcgi";
        const string create = "/create_objects.fcgi";
        var active = false;
        using var app = WithDevice(factory, new Stub(), delayAt: loginFirst ? login : create, delayValidation: () =>
        {
            if (!active)
                return Task.CompletedTask;
            entered.TrySetResult();
            return release.Task;
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var password = await ConnectAdministratorAsync(client);
        var loginForm = PostForm(await Page(client, "/Auth/Login"), "/Auth/Login");
        var createForm = PostForm(await Page(client, "/Groups/Create"), "/Groups/Create");
        Task<HttpResponseMessage> Send(bool authenticate)
        {
            var form = authenticate ? loginForm : createForm;
            Dictionary<string, string> fields = authenticate
                ? new() { ["Username"] = "fixture", ["Password"] = password }
                : new() { ["Name"] = "SyntheticGroup" };
            fields["__RequestVerificationToken"] = AntiforgeryToken(form);
            return client.PostAsync(FormAction(form), new FormUrlEncodedContent(fields), _token);
        }

        _devicePosts.Clear();
        active = true;
        var first = Send(loginFirst);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), _token);
        var second = Send(!loginFirst);
        var third = Send(!loginFirst);
        try
        {
            var overflow = await Task.WhenAny(second, third).WaitAsync(TimeSpan.FromSeconds(5), _token);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await overflow).StatusCode);
            Assert.Equal(loginFirst ? login : create, Assert.Single(_devicePosts));
        }
        finally
        {
            release.TrySetResult();
        }
        using var initial = await first;
        using var a = await second;
        using var b = await third;
        Assert.Equal(HttpStatusCode.Redirect, initial.StatusCode);
        Assert.Single(new[] { a, b }, response => response.StatusCode == (loginFirst ? HttpStatusCode.BadRequest : HttpStatusCode.Redirect));
        Assert.Equal(loginFirst ? new[] { login } : new[] { create, login }, _devicePosts.ToArray());
    }

    [Fact]
    public async Task Stale_device_context_allows_local_logout_only_with_valid_antiforgery()
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        const string logout = "/Auth/LocalLogout";
        var oldToken = AntiforgeryToken(PostForm(await Page(client, "/"), logout));
        await Post(client, "/Session/Status", "/Session/Clear", new());
        using var blocked = await client.PostAsync(logout, null, _token);
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        using var result = await client.PostAsync(logout, new FormUrlEncodedContent(
            new Dictionary<string, string> { ["__RequestVerificationToken"] = oldToken }), _token);
        Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        using var protectedPage = await client.GetAsync("/Session/Status", _token);
        Assert.StartsWith("/Auth/LocalLogin", protectedPage.Headers.Location!.AbsolutePath);
    }

    [Theory]
    [InlineData("/Groups/Create", "/create_objects.fcgi", true)]
    [InlineData("/Groups/Edit/1", "/modify_objects.fcgi", true)]
    [InlineData("/Groups/Delete/1", "/destroy_objects.fcgi", true)]
    [InlineData("/Groups/Edit/1", "/modify_objects.fcgi", false)]
    [InlineData("/Auth/Login", "/login.fcgi", true)]
    public async Task Stale_device_form_requires_reload_before_sending_to_new_session(string path, string endpoint, bool switchDevice)
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var password = await ConnectAdministratorAsync(client);
        var oldForm = PostForm(await Page(client, path), path);
        if (switchDevice)
            await Post(client, "/", "/Home/ConnectToDevice", new() { ["Scheme"] = "http", ["Host"] = "127.0.0.1", ["Port"] = "6601" });
        Dictionary<string, string> credentials = new() { ["Username"] = "fixture", ["Password"] = password };
        if (path != "/Auth/Login")
            await Post(client, "/Auth/Login", "/Auth/Login", new(credentials));

        _devicePosts.Clear();
        Dictionary<string, string> fields = path == "/Auth/Login" ? credentials : new() { ["Id"] = "1", ["Name"] = "SyntheticGroup" };
        fields["__RequestVerificationToken"] = AntiforgeryToken(oldForm);
        using var stale = await client.PostAsync(FormAction(oldForm), new FormUrlEncodedContent(fields), _token);
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Empty(_devicePosts);

        await Post(client, path, path, fields);
        Assert.Single(_devicePosts, call => call == endpoint);
    }

    [Theory]
    [InlineData("/Session/Validate", HttpStatusCode.Redirect)]
    [InlineData("/OperationModes/ValidateSession", HttpStatusCode.OK)]
    public async Task DelayedExpiry_CannotOverwriteNewLogin_WhenAnotherWriteIsQueued(string path, HttpStatusCode expected)
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var app = WithDevice(factory, runtime, delayValidation: () =>
        {
            entered.SetResult();
            return release.Task;
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var password = await ConnectAdministratorAsync(client);
        var token = AntiforgeryToken(PostForm(await Page(client, "/Auth/Login"), "/Auth/Login"));
        Task<HttpResponseMessage> Login() => client.PostAsync("/Auth/Login", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["Username"] = "fixture", ["Password"] = password, ["__RequestVerificationToken"] = token }), _token);
        runtime.ConfigureScenario("session-expired", endpoint: "/session_is_valid.fcgi");
        _devicePosts.Clear();
        var validation = client.PostAsync(path, new FormUrlEncodedContent(
            new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), _token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), _token);
        var first = Login();
        var second = Login();
        try
        {
            var rejected = await Task.WhenAny(first, second).WaitAsync(TimeSpan.FromSeconds(5), _token);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await rejected).StatusCode);
            Assert.DoesNotContain("/login.fcgi", _devicePosts);
        }
        finally
        {
            release.SetResult();
        }
        using var validationResponse = await validation;
        Assert.Equal(expected, validationResponse.StatusCode);
        using var a = await first;
        using var b = await second;
        Assert.Single(new[] { a, b }, response => response.StatusCode == HttpStatusCode.Redirect);
        Assert.Single(_devicePosts, path => path == "/login.fcgi");
        Assert.Contains("Sessão em contexto", WebUtility.HtmlDecode(await Page(client, "/Session/Status")));
    }

    [Theory]
    [InlineData("normal", true)]
    [InlineData("empty-success", true)]
    [InlineData("accepted-pending", false)]
    [InlineData("error-envelope", false)]
    [InlineData("wrong-content-type", false)]
    [InlineData("binary-empty-object", false)]
    [InlineData("invalid-json", false)]
    [InlineData("server-error", false)]
    public async Task DeviceLogout_ReportsOutcomeAndNeverRetriesOrEndsLocalAccount(string scenario, bool accepted)
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        using var app = WithDevice(factory, runtime);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        _devicePosts.Clear();
        const string endpoint = "/logout.fcgi";
        runtime.ConfigureScenario(scenario, endpoint: endpoint);
        using var blocked = await client.PostAsync("/Auth/Logout", null, _token);
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Empty(_devicePosts);
        await Post(client, "/Auth/Status", "/Auth/Logout", new());
        var home = WebUtility.HtmlDecode(await Page(client, "/"));
        Assert.Contains(accepted ? "alert-success" : "alert-danger", home);
        Assert.Contains(accepted ? "Resposta de logout aceita." : "Encerramento remoto não confirmado.", home);
        Assert.DoesNotContain("synthetic_failure", home);
        Assert.DoesNotContain(runtime.Device.Session, home);
        var status = WebUtility.HtmlDecode(await Page(client, "/Auth/Status"));
        Assert.Contains("Ausente", status);
        Assert.Contains("127.0.0.1", status);
        await Post(client, "/Auth/Status", "/Auth/Logout", new());
        Assert.Contains("Nenhuma sessão de login ativa.", WebUtility.HtmlDecode(await Page(client, "/")));
        Assert.Equal(endpoint, Assert.Single(_devicePosts));
        Assert.Contains("Healthy", await Page(client, "/health/details"));
    }

    [Fact]
    public async Task CrossSiteLogout_ShowsConfirmationAndPreservesDeviceSession()
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        _devicePosts.Clear();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/Auth/Logout");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        using var response = await client.SendAsync(request, _token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Auth/Status", response.Headers.Location!.OriginalString);
        var page = WebUtility.HtmlDecode(await Page(client, "/Auth/Status"));
        Assert.Contains("Confirme o logout", page);
        Assert.Contains("Disponível", page);
        Assert.Contains("alert-warning", page);
        Assert.DoesNotContain("Confirme o logout", WebUtility.HtmlDecode(await Page(client, "/Auth/Status")));
        Assert.Empty(_devicePosts);
    }

    [Theory]
    [InlineData("session-expired", true)]
    [InlineData("validity-error", false)]
    [InlineData("duplicate-validity", false)]
    [InlineData("binary-validity", false)]
    [InlineData("array-validity", false)]
    [InlineData("scalar-validity", false)]
    [InlineData("normal", false)]
    public async Task ModeValidation_OnlyExplicitExpiryStopsFurtherDeviceRequests(string scenario, bool expired)
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        using var app = WithDevice(factory, runtime);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        const string action = "/OperationModes/ValidateSession";
        const string endpoint = "/session_is_valid.fcgi";
        runtime.ConfigureScenario(scenario, endpoint: endpoint);
        var page = await Page(client, "/OperationModes");
        if (expired)
            Assert.Contains("<strong>Inválida</strong>", WebUtility.HtmlDecode(page));
        var token = AntiforgeryToken(PostForm(page, action));
        _devicePosts.Clear();
        using var blocked = await client.PostAsync(action, null, _token);
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Empty(_devicePosts);

        async Task<string> ValidateAsync()
        {
            using var response = await client.PostAsync(action, new FormUrlEncodedContent(
                new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), _token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(_token));
        }

        var result = await ValidateAsync();
        Assert.Single(_devicePosts, path => path == endpoint);
        Assert.DoesNotContain("synthetic_failure", result);
        Assert.DoesNotContain(runtime.Device.Session, result);
        if (expired)
        {
            Assert.Equal(endpoint, Assert.Single(_devicePosts));
            Assert.Contains("Refaça o login", result);
            Assert.Contains("Aguardando autenticação", result);
            Assert.DoesNotContain("Sem equipamento conectado", result);
            Assert.Contains("<strong>Inválida</strong>", result);
            Assert.Contains("Entrar no equipamento", result);
            Assert.Contains("href=\"/Auth/Login\"", result);
        }
        else
        {
            Assert.Contains(scenario == "normal" ? "validada com sucesso" : "não pôde ser confirmada", result);
        }
        runtime.ConfigureScenario("normal");
        _devicePosts.Clear();
        var retry = await ValidateAsync();
        if (expired)
        {
            Assert.Empty(_devicePosts);
            Assert.Contains("É necessário conectar-se e autenticar", retry);
        }
        else
        {
            Assert.Contains("validada com sucesso", retry);
            Assert.Single(_devicePosts, path => path == endpoint);
        }
        var status = WebUtility.HtmlDecode(await Page(client, "/Session/Status"));
        Assert.Contains(expired ? "Sessão ausente" : "Sessão em contexto", status);
        Assert.Contains("127.0.0.1", status);
        Assert.Contains("Healthy", await Page(client, "/health/details"));
    }

    [Fact]
    public async Task NestedInformation_ConnectsAndDisplaysTheRootFirmwareVersion()
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        using var app = WithDevice(factory, runtime);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        runtime.ConfigureScenario("nested-information", endpoint: "/system_information.fcgi");
        await Post(client, "/", "/Home/ConnectToDevice", new()
        {
            ["Scheme"] = "http",
            ["Host"] = "127.0.0.1",
            ["Port"] = "6601"
        });
        var home = WebUtility.HtmlDecode(await Page(client, "/"));
        Assert.Contains("127.0.0.1:6601", home);
        Assert.Matches(@"<span>Firmware</span>\s*<strong>1</strong>", home);
        Assert.Contains("Sessão ausente", WebUtility.HtmlDecode(await Page(client, "/Session/Status")));
    }

    [Theory]
    [InlineData("binary-information")]
    [InlineData("duplicate-serial")]
    [InlineData("information-error")]
    public async Task InvalidIdentification_DoesNotReplaceTheConnectedDeviceOrItsSession(string scenario)
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        string? validated = null;
        using var app = WithDevice(factory, runtime, (request, _) =>
        {
            if (request.Path == "/session_is_valid.fcgi")
                validated = request.Query["session"];
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        runtime.ConfigureScenario(scenario, endpoint: "/system_information.fcgi");
        _devicePosts.Clear();
        await Post(client, "/", "/Home/ConnectToDevice", new()
        {
            ["Scheme"] = "http",
            ["Host"] = "127.0.0.1",
            ["Port"] = "6601"
        });
        Assert.Contains("/system_information.fcgi", _devicePosts);
        var status = WebUtility.HtmlDecode(await Page(client, "/Session/Status"));
        Assert.Contains("resposta inválida da API", status);
        Assert.DoesNotContain("synthetic_failure", status);
        Assert.Contains("127.0.0.1:6600", status);
        Assert.DoesNotContain("127.0.0.1:6601", status);
        await Post(client, "/Session/Status", "/Session/Validate", new());
        Assert.Equal(runtime.Device.Session, validated);
    }

    [Theory]
    [InlineData("duplicate-session")]
    [InlineData("array-login")]
    [InlineData("binary-login")]
    public async Task InvalidLoginResponse_RejectsNewTokensAndReusesOnlyThePreviousBinding(string scenario)
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        string? validated = null;
        using var app = WithDevice(factory, runtime, (request, _) =>
        {
            if (request.Path == "/session_is_valid.fcgi")
                validated = request.Query["session"];
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var password = await ConnectAdministratorAsync(client);
        runtime.ConfigureScenario(scenario, endpoint: "/login.fcgi");
        _devicePosts.Clear();
        var token = AntiforgeryToken(PostForm(await Page(client, "/Auth/Login"), "/Auth/Login"));
        using var response = await client.PostAsync("/Auth/Login", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["Username"] = "fixture", ["Password"] = password, ["__RequestVerificationToken"] = token }), _token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(_token));
        Assert.Contains("A resposta do dispositivo não continha uma sessão válida.", html);
        Assert.DoesNotContain("fixture-first", html);
        Assert.DoesNotContain("fixture-second", html);
        Assert.DoesNotContain(password, html);
        Assert.Equal("/login.fcgi", Assert.Single(_devicePosts));
        await Post(client, "/Session/Status", "/Session/Validate", new());
        Assert.Equal(runtime.Device.Session, validated);
    }

    [Theory]
    [InlineData("session-expired", true)]
    [InlineData("unexpected-json", false)]
    [InlineData("duplicate-validity", false)]
    [InlineData("validity-error", false)]
    [InlineData("binary-validity", false)]
    [InlineData("array-validity", false)]
    [InlineData("scalar-validity", false)]
    [InlineData("server-error", false)]
    public async Task DeviceValidation_DiscardsOnlyConfirmedExpiredSessions(string scenario, bool expired)
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        using var app = WithDevice(factory, runtime);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        const string status = "/Session/Status";
        const string endpoint = "/session_is_valid.fcgi";
        runtime.ConfigureScenario(scenario, endpoint: endpoint);
        _devicePosts.Clear();
        await Post(client, status, "/Session/Validate", new());
        var result = WebUtility.HtmlDecode(await Page(client, status));
        Assert.Contains("alert-danger", result);
        Assert.Contains(expired ? "Sessão ausente" : "Sessão em contexto", result);
        Assert.DoesNotContain(runtime.Device.Session, result);
        Assert.Contains("127.0.0.1", result);
        Assert.Contains(endpoint, _devicePosts);
        Assert.DoesNotContain("/logout.fcgi", _devicePosts);
        Assert.DoesNotContain("synthetic_failure", result);
        if (scenario is "unexpected-json" or "duplicate-validity" or "validity-error" or "binary-validity"
            or "array-validity" or "scalar-validity")
            Assert.Contains("Não foi possível confirmar a validade da sessão.", result);

        runtime.ConfigureScenario("normal");
        _devicePosts.Clear();
        await Post(client, status, "/Session/Validate", new());
        var retry = WebUtility.HtmlDecode(await Page(client, status));
        Assert.Contains(expired ? "Não há uma sessão ativa para validar." : "Sessão válida!", retry);
        Assert.Equal(expired ? 0 : 1, _devicePosts.Count(path => path == endpoint));
        Assert.Contains("Healthy", await Page(client, "/health/details"));
    }

    [Fact]
    public async Task DeviceSession_RequiresProtectedPostAndClearsOnlyTheLocalConnection()
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        using var app = WithDevice(factory, runtime);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        const string status = "/Session/Status";
        using var anonymous = await client.GetAsync(status, _token);
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        Assert.Equal("/Auth/LocalLogin", anonymous.Headers.Location!.AbsolutePath);
        await ConnectAdministratorAsync(client);
        var page = await Page(client, status);
        Assert.DoesNotContain(runtime.Device.Session, page);
        Assert.DoesNotContain("Ver sessões persistidas", WebUtility.HtmlDecode(page));
        Assert.Contains("href=\"/Auth/Login\"", page);
        foreach (var path in new[] { "/Session/Validate", "/Session/Clear" })
        {
            var form = PostForm(page, path);
            Assert.Equal(2, form.Split("name=\"__RequestVerificationToken\"").Length);
            using var rejected = await client.PostAsync(path, new FormUrlEncodedContent([]), _token);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        await Post(client, status, "/Session/Validate", new());
        Assert.Contains("Sessão válida!", WebUtility.HtmlDecode(await Page(client, status)));
        Assert.Contains("/session_is_valid.fcgi", _devicePosts);
        _devicePosts.Clear();
        await Post(client, status, "/Session/Clear", new());
        var cleared = WebUtility.HtmlDecode(await Page(client, status));
        Assert.Contains("Sessão ausente", cleared);
        Assert.Contains("Não definido", cleared);
        var modes = WebUtility.HtmlDecode(await Page(client, "/OperationModes"));
        Assert.Contains("href=\"#connectionPanel\">Conectar equipamento", modes);
        Assert.Contains("Aguardando equipamento", modes);
        Assert.Contains("id=\"connectionPanel\"", modes);
        Assert.DoesNotContain(">Entrar no equipamento</a>", modes);
        await Post(client, status, "/Session/Validate", new());
        Assert.Contains("Não há uma sessão ativa para validar.", WebUtility.HtmlDecode(await Page(client, status)));
        await Post(client, status, "/Session/Clear", new());
        var repeated = WebUtility.HtmlDecode(await Page(client, status));
        Assert.Contains("Não havia sessão ativa do equipamento.", repeated);
        Assert.Contains("alert-warning", repeated);
        Assert.DoesNotContain("/logout.fcgi", _devicePosts);
        Assert.DoesNotContain("/session_is_valid.fcgi", _devicePosts);
        Assert.Contains("Healthy", await Page(client, "/health/details"));
    }
}
