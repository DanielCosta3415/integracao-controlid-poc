extern alias ControlIdDeviceStub;

using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Push;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Stub = ControlIdDeviceStub::StubRuntimeState;
using Router = ControlIdDeviceStub::StubEndpointRouter;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class ConnectedApplicationTests
{
    private readonly CancellationToken _token = TestContext.Current.CancellationToken;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _devicePosts = new();

    private WebApplicationFactory<Program> WithDevice(PocWebApplicationFactory factory, Stub runtime,
        Action<HttpRequest, byte[]>? observe = null, Func<Task>? delayValidation = null) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddHttpClient(OfficialApiInvokerService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(sp => new DeviceHandler(runtime, sp, _devicePosts, observe, delayValidation))));

    private async Task<string> ConnectAdministratorAsync(HttpClient client)
    {
        using var anonymous = await client.GetAsync("/Groups", _token);
        using var denied = await client.GetAsync("/health/details", _token);
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/Auth/LocalLogin", denied.Headers.Location!.AbsolutePath);
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        Assert.Contains("/Auth/LocalLogin", anonymous.Headers.Location!.AbsolutePath);
        var password = Guid.NewGuid().ToString("N");
        var login = new Dictionary<string, string> { ["Username"] = "fixture", ["Password"] = password };
        await Post(client, "/Auth/Register", "/Auth/Register", new(login)
        {
            ["Name"] = "Synthetic Operator",
            ["Email"] = "fixture@example.invalid",
            ["Phone"] = "5511000000000",
            ["ConfirmPassword"] = password
        });
        await Post(client, "/Auth/LocalLogin", "/Auth/LocalLogin", login);
        var diagnostics = JsonNode.Parse(await Page(client, "/health/details"))!;
        foreach (var check in new[] { "self", "sqlite-runtime-state", "sensitive-data-protection" })
        {
            var entry = diagnostics["checks"]![check]!;
            Assert.Equal("Healthy", entry["status"]!.GetValue<string>());
            Assert.Null(entry["exception"]);
        }
        await Post(client, "/", "/Home/ConnectToDevice", new()
        {
            ["Scheme"] = "http",
            ["Host"] = "127.0.0.1",
            ["Port"] = "6600"
        });
        await Post(client, "/Auth/Login", "/Auth/Login", login);
        return password;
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
    public async Task BinaryIdentification_DoesNotReplaceTheConnectedDeviceOrItsSession()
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
        runtime.ConfigureScenario("binary-information", endpoint: "/system_information.fcgi");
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
        Assert.Contains("127.0.0.1:6600", status);
        Assert.DoesNotContain("127.0.0.1:6601", status);
        await Post(client, "/Session/Status", "/Session/Validate", new());
        Assert.Equal(runtime.Device.Session, validated);
    }

    [Theory]
    [InlineData("duplicate-session")]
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
        if (scenario is "unexpected-json" or "duplicate-validity" or "validity-error" or "binary-validity")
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

    [Fact]
    public async Task Administrator_ConnectsToSyntheticDevice_AndNavigatesProtectedModules()
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        using var app = WithDevice(factory, runtime);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var password = await ConnectAdministratorAsync(client);
        foreach (var module in new[] { "Home", "Auth/Status", "Groups", "Users", "Cards", "AccessLogs",
            "AccessRules", "BiometricTemplates", "ChangeLogs", "Devices", "Config", "Catra", "Logo",
            "Media", "OfficialApi", "OfficialEvents", "OfficialObjects", "OperationModes", "Privacy",
            "ProductSpecific", "PushCenter", "QRCodes", "RemoteActions", "Workspace", "DocumentedFeatures",
            "AdvancedOfficial", "System/Info", "Hardware/Status", "Hardware/Gpio", "Hardware/DoorState",
            "Workspace/Domain/people", "Workspace/Domain/infrastructure", "Workspace/Domain/operations" })
        {
            var html = await Page(client, "/" + module);
            Assert.Contains("id=\"mainContent\"", html);
            Assert.Contains("<h1", html);
            Assert.DoesNotContain(runtime.Device.Session, html);
            Assert.DoesNotContain(password, html);
        }

        await CheckProtectedFormsAsync(client, runtime.Device.Session, password);
        await CheckDeviceRecordsAsync(client);
        var records = runtime.Device.LoadObjects(new JsonObject { ["object"] = "templates" });
        var templates = System.Text.Json.JsonSerializer.SerializeToNode(records)!["templates"]!.AsArray();
        var record = Assert.Single(templates)!;
        var template = record["template"]!.GetValue<string>();
        Assert.NotEmpty(template);
        var details = WebUtility.HtmlDecode(await Page(client, $"/BiometricTemplates/Details/{record["id"]}"));
        Assert.Contains("Conteúdo protegido", details);
        Assert.DoesNotContain(template, details);
        await CheckEventDetailsAsync(client, app.Services);
        using var missingDomain = await client.GetAsync("/Workspace/Domain/unknown-fixture", _token);
        Assert.Equal(HttpStatusCode.NotFound, missingDomain.StatusCode);

        using var rejected = await client.PostAsync("/Groups/Create", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Name"] = "ForbiddenGroup"
        }), _token);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        await Post(client, "/Groups/Create", "/Groups/Create", new() { ["Name"] = "SyntheticGroup" });
        var groups = await Page(client, "/Groups");
        Assert.Contains("SyntheticGroup", groups);
        Assert.DoesNotContain("ForbiddenGroup", groups);
        await AssertRejectedUploadsAsync(client);
        Assert.Contains("Sessão em contexto", WebUtility.HtmlDecode(await Page(client, "/Session/Status")));
        await Post(client, "/Session/Status", "/Session/Clear", new());
        var cleared = WebUtility.HtmlDecode(await Page(client, "/Session/Status"));
        Assert.Contains("Sessão ausente", cleared);
        Assert.Contains("Não definido", cleared);
        Assert.DoesNotContain("SyntheticGroup", await Page(client, "/Groups"));
        await Post(client, "/", "/Auth/LocalLogout", new());
        using var loggedOut = await client.GetAsync("/Groups", _token);
        Assert.Equal(HttpStatusCode.Redirect, loggedOut.StatusCode);
        Assert.Contains("/Auth/LocalLogin", loggedOut.Headers.Location!.AbsolutePath);
    }

    private async Task CheckDeviceRecordsAsync(HttpClient client)
    {
        foreach (var (module, label) in new[]
        {
            ("Groups", "Administrators"), ("Cards", "1234567890"), ("AccessRules", "Office Hours")
        })
        {
            var listing = await Page(client, $"/{module}");
            foreach (var action in new[] { "Details", "Edit", "Delete" })
            {
                var url = $"/{module}/{action}/1";
                Assert.Contains($"href=\"{url}\"", listing);
                var html = await Page(client, url);
                Assert.Contains(label, html);
                if (action != "Details")
                {
                    Assert.NotEmpty(AntiforgeryToken(PostForm(html, url)));
                }
            }
            Assert.Contains(label, await Page(client, $"/{module}/Details/1"));
            using var missing = await client.GetAsync($"/{module}/Details/0", _token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        Assert.Contains("Ada Lovelace", await Page(client, "/Users/Details/1"));
        foreach (var (page, action) in new[]
        {
            ("Cards/Create", "Cards/Create"), ("Config/Diagnostics", "Config/PingTest"),
            ("Config/Official", "Config/GetOfficial"), ("Media/AdMode", "Media/UploadAdVideo")
        })
        {
            var html = await Page(client, "/" + page);
            Assert.NotEmpty(AntiforgeryToken(PostForm(html, "/" + action)));
        }
    }

    private async Task CheckEventDetailsAsync(HttpClient client, IServiceProvider services)
    {
        var eventId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        const string raw = """{"label":"<sample>"}""";
        using (var scope = services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<IntegracaoControlIDContext>();
            database.MonitorEvents.Add(new MonitorEventLocal
            {
                EventId = eventId,
                EventType = "fixture-event",
                RawJson = raw,
                Payload = "event-body",
                ReceivedAt = DateTime.UtcNow
            });
            database.PushCommands.Add(new PushCommandLocal
            {
                CommandId = commandId,
                CommandType = "fixture-command",
                Status = "success",
                RawJson = PushCommandStatuses.ResultPrefix + raw,
                Payload = "command-body",
                ReceivedAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow
            });
            await database.SaveChangesAsync(_token);
        }

        foreach (var (module, id, type) in new[]
        {
            ("OfficialEvents", eventId, "event"), ("PushCenter", commandId, "command")
        })
        {
            var path = $"/{module}/Details";
            var html = await Page(client, $"{path}/{id}");
            Assert.Contains(id.ToString(), html);
            Assert.Contains($"fixture-{type}", html);
            Assert.Contains($"{type}-body", html);
            Assert.Contains("&lt;sample&gt;", html);
            Assert.DoesNotContain("<sample>", html);
            Assert.DoesNotContain(PushCommandStatuses.ResultPrefix, html);
            foreach (var suffix in new[] { "", "/" + Guid.Empty })
            {
                using var response = await client.GetAsync(path + suffix, _token);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }
        }
    }

    private async Task<string> Page(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, _token);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {response.StatusCode}");
        return await response.Content.ReadAsStringAsync(_token);
    }

    private async Task AssertRejectedUploadsAsync(HttpClient client)
    {
        Assert.Contains("/create_objects.fcgi", _devicePosts);
        foreach (var (form, path, field, message) in new[]
        {
            ("/System/Network", "/System/UploadSslCertificate", "CertificateFile", "Envie um certificado PEM"),
            ("/System/Vpn", "/System/UploadVpnFile", "VpnFile", "Envie um arquivo OpenVPN"),
            ("/AdvancedOfficial/FacialEnroll", "/AdvancedOfficial/TestImage", "TestFile", "Envie apenas arquivos JPG ou PNG"),
            ("/AdvancedOfficial/FacialEnroll", "/AdvancedOfficial/SetImageList", "BatchFiles", "Envie apenas arquivos JPG ou PNG"),
            ("/ProductSpecific", "/ProductSpecific/UploadSipAudio", "SipAudioFile", "Envie um arquivo WAV"),
            ("/ProductSpecific", "/ProductSpecific/UploadAccessAudio", "AccessAudioFile", "Envie um arquivo WAV")
        })
        {
            var html = await Page(client, form);
            var upload = PostForm(html, path);
            Assert.Contains($"name=\"{field}\"", upload);
            using var body = new MultipartFormDataContent();
            body.Add(new StringContent(AntiforgeryToken(upload)), "__RequestVerificationToken");
            body.Add(new ByteArrayContent([1, 2, 3]), field, "fixture.txt");
            _devicePosts.Clear();
            using var response = await client.PostAsync(path, body, _token);
            Assert.True(response.StatusCode == HttpStatusCode.OK, path);
            var result = await response.Content.ReadAsStringAsync(_token);
            Assert.True(result.Contains("alert-danger", StringComparison.Ordinal), path);
            Assert.Contains(message, WebUtility.HtmlDecode(result));
            Assert.Empty(_devicePosts);
            Assert.DoesNotContain("fixture.txt", result);
        }
    }

    private async Task CheckProtectedFormsAsync(HttpClient client, string session, string password)
    {
        foreach (var (path, field) in new[]
        {
            ("/AdvancedOfficial/CameraCapture", "Camera"),
            ("/AdvancedOfficial/NetworkInterlock", "InterlockEnabled"),
            ("/AdvancedOfficial/ExportObjects", "ObjectName"),
            ("/AdvancedOfficial/RemoteLedControl", "Color"),
            ("/Hardware/ValidateBiometry", "BiometryFile"),
            ("/Hardware/RelayAction", "DoorNumber"),
            ("/RemoteActions/Authorization", "PortalId"),
            ("/RemoteActions/Enroll", "UserId"),
            ("/System/LoginCredentials", "Password"),
            ("/System/HashPassword", "Password"),
            ("/Users/Create", "Registration"),
            ("/Devices/Create", "SerialNumber"),
            ("/AccessRules/Create", "Priority")
        })
        {
            var html = await Page(client, path);
            Assert.DoesNotContain(session, html);
            Assert.DoesNotContain(password, html);
            var target = PostForm(html, path);
            Assert.Contains($"name=\"{field}\"", target);
            Assert.NotEmpty(AntiforgeryToken(target));
            if (field == "BiometryFile")
                Assert.Contains("multipart/form-data", target);
            if (field == "Password")
            {
                var inputs = Regex.Matches(target, @"<input\b[^>]*>", RegexOptions.None, TimeSpan.FromSeconds(2));
                var passwordInput = Assert.Single(inputs, input => input.Value.Contains("name=\"Password\"", StringComparison.Ordinal));
                Assert.Contains("type=\"password\"", passwordInput.Value);
            }
        }
    }

    private static string FormAction(string form)
    {
        var action = Regex.Match(form, """^<form\b[^>]*\saction="([^"]+)"(?=\s|>)""",
            RegexOptions.None, TimeSpan.FromSeconds(2));
        return WebUtility.HtmlDecode(action.Groups[1].Value);
    }

    private static string PostForm(string html, string path)
    {
        var forms = Regex.Matches(html, @"<form\b[^>]*>.*?</form>", RegexOptions.Singleline,
            TimeSpan.FromSeconds(2));
        var target = Assert.Single(forms, form => FormAction(form.Value).Split('?', 2)[0] == path);
        Assert.Contains("method=\"post\"", target.Value, StringComparison.OrdinalIgnoreCase);
        return target.Value;
    }

    private static string AntiforgeryToken(string html)
    {
        var match = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""");
        Assert.True(match.Success);
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private async Task Post(HttpClient client, string form, string path, Dictionary<string, string> fields)
    {
        var html = await Page(client, form);
        var target = PostForm(html, path);
        fields["__RequestVerificationToken"] = AntiforgeryToken(target);
        using var response = await client.PostAsync(FormAction(target), new FormUrlEncodedContent(fields), _token);
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, $"{path}: {response.StatusCode}");
    }

    private sealed class DeviceHandler(Stub runtime, IServiceProvider services,
        System.Collections.Concurrent.ConcurrentQueue<string> posts, Action<HttpRequest, byte[]>? observe,
        Func<Task>? delayValidation) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.Equal("127.0.0.1", uri.Host);
            if (request.Method == HttpMethod.Post)
                posts.Enqueue(uri.AbsolutePath);
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Path = uri.AbsolutePath;
            context.Request.Method = request.Method.Method;
            context.Request.QueryString = new QueryString(uri.Query);
            context.Request.ContentType = request.Content?.Headers.ContentType?.ToString();
            var body = request.Content is null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            using var input = new MemoryStream(body, writable: false);
            context.Request.Body = input;
            context.Request.ContentLength = body.Length;
            observe?.Invoke(context.Request, body);
            var json = body.Length > 0 && context.Request.HasJsonContentType() ? JsonNode.Parse(body) : null;
            using var output = new MemoryStream();
            context.Response.Body = output;
            context.RequestAborted = cancellationToken;
            var scenario = await ControlIdDeviceStub::StubScenarioResponder.TryCreateAsync(context, runtime, uri.AbsolutePath);
            if (delayValidation != null && uri.AbsolutePath == "/session_is_valid.fcgi")
                await delayValidation().WaitAsync(cancellationToken);
            var result = scenario ?? Router.Route(context.Request, uri.AbsolutePath, json, runtime, runtime.Device);
            await result.ExecuteAsync(context);
            var content = new ByteArrayContent(output.ToArray());
            content.Headers.TryAddWithoutValidation("Content-Type", context.Response.ContentType);
            return new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode) { Content = content };
        }
    }
}
