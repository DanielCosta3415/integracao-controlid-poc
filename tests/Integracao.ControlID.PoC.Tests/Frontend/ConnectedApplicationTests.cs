extern alias ControlIdDeviceStub;

using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Push;
using Integracao.ControlID.PoC.Tests.TestSupport;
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
    private string? _loadResponse;

    private WebApplicationFactory<Program> WithDevice(PocWebApplicationFactory factory, Stub runtime,
        Action<HttpRequest, byte[]>? observe = null, Func<Task>? delayValidation = null, string? loseResponseAt = null,
        string delayAt = "/session_is_valid.fcgi") =>
        factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddHttpClient(OfficialApiInvokerService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(sp => new DeviceHandler(runtime, sp, _devicePosts, observe, delayValidation, delayAt, loseResponseAt, () => _loadResponse))));

    [Theory]
    [InlineData("AccessLogs", "access_logs", "Nenhum registro de acesso")]
    [InlineData("ChangeLogs", "change_logs", "Nenhum log de alteração")]
    [InlineData("Catra", "catra_events", "Nenhum evento de catraca")]
    public async Task History_reads_distinguish_invalid_empty_and_confirmed_pages(string module, string collection, string empty)
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var path = "/" + module;
        var rows = string.Join(",", Enumerable.Range(1, 100).Select(id => $$"""{"id":{{id}}}"""));
        foreach (var invalid in new[]
        {
            "{}", "null", $$"""{"{{collection}}":null}""",
            $$"""{"{{collection}}":[],"error":"private-marker"}""",
            $$"""{"{{collection}}":[{{rows}},{"id":1}]}""",
            $$"""{"{{collection}}":[{"id":1,"ID":2}]}"""
        })
        {
            _loadResponse = invalid;
            var html = WebUtility.HtmlDecode(await Page(client, path));
            Assert.Contains("Consulta indisponível", html);
            Assert.DoesNotContain(empty, html);
            Assert.DoesNotContain("private-marker", html);
            Assert.DoesNotContain(path + "/Details/", html);
            Assert.DoesNotContain("rel=\"next\"", html);
            using var detail = await client.GetAsync(path + "/Details/1", _token);
            Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
            if (module == "Catra")
            {
                using var preview = await client.GetAsync(path + "/Delete/1", _token);
                Assert.Equal(HttpStatusCode.NotFound, preview.StatusCode);
            }
        }

        _loadResponse = $$"""{"{{collection}}":[]}""";
        var confirmed = WebUtility.HtmlDecode(await Page(client, path));
        Assert.Contains(empty, confirmed);
        Assert.DoesNotContain("Consulta indisponível", confirmed);
        _loadResponse = $$"""{"metadata":[],"{{collection}}":[{{rows}},{"id":101}]}""";
        var recovered = await Page(client, path);
        Assert.Contains(path + "/Details/100\"", recovered);
        Assert.DoesNotContain(path + "/Details/101\"", recovered);
        Assert.Contains("rel=\"next\"", recovered);
        Assert.DoesNotContain("/destroy_objects.fcgi", _devicePosts);
        Assert.DoesNotContain("/execute_actions.fcgi", _devicePosts);
    }

    [Theory]
    [InlineData("Groups", "groups")]
    [InlineData("Users", "users")]
    [InlineData("Cards", "cards")]
    [InlineData("Devices", "devices")]
    [InlineData("QRCodes", "qrcodes")]
    [InlineData("AccessRules", "access_rules")]
    [InlineData("BiometricTemplates", "templates")]
    public async Task Navigation_rechecks_identity_and_distinguishes_an_empty_page_from_an_empty_catalog(string module, string collection)
    {
        using var factory = new PocWebApplicationFactory();
        var reads = new List<(int Offset, int? Id)>();
        using var app = WithDevice(factory, new Stub(), (request, body) =>
        {
            if (request.Path != "/load_objects.fcgi")
                return;

            var query = JsonNode.Parse(body)!;
            Assert.Equal(collection, query["object"]!.GetValue<string>());
            Assert.Equal(101, query["limit"]!.GetValue<int>());
            reads.Add((query["offset"]!.GetValue<int>(), query["where"]?[collection]?["id"]?.GetValue<int>()));
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var path = "/" + module;
        var page = string.Join(",", Enumerable.Range(1, 101).Select(id => $$"""{"id":{{id}}}"""));
        _loadResponse = $$"""{"{{collection}}":[{{page}}]}""";
        Assert.Contains("rel=\"next\"", await Page(client, path));
        foreach (var action in new[] { "Details", "Edit", "Delete" })
        {
            var form = await Page(client, $"{path}/{action}/1?page=2");
            Assert.DoesNotContain("rel=\"next\"", form);
            Assert.DoesNotContain("rel=\"prev\"", form);
        }

        _loadResponse = $$"""{"{{collection}}":[]}""";
        var empty = WebUtility.HtmlDecode(await Page(client, path + "?page=2"));
        Assert.Contains("nesta página", empty);
        Assert.Contains($"href=\"{path}?page=1\" rel=\"prev\"", empty);
        Assert.DoesNotContain("rel=\"next\"", empty);
        Assert.DoesNotContain("Consulta indisponível", empty);
        Assert.DoesNotContain("Cadastre um equipamento", empty);
        Assert.DoesNotContain("para iniciar o cadastro", empty);

        _loadResponse = $$"""{"{{collection}}":[{"id":2}]}""";
        foreach (var action in new[] { "Details", "Edit", "Delete" })
        {
            using var missing = await client.GetAsync($"{path}/{action}/1", _token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        var refreshed = await Page(client, path + "?page=1");
        Assert.Contains(path + "/Details/2\"", refreshed);
        Assert.DoesNotContain(path + "/Details/1\"", refreshed);
        Assert.Equal(new (int Offset, int? Id)[]
        {
            (0, null), (0, 1), (0, 1), (0, 1),
            (100, null), (0, 1), (0, 1), (0, 1), (0, null)
        }, reads);
        Assert.DoesNotContain("/modify_objects.fcgi", _devicePosts);
        Assert.DoesNotContain("/destroy_objects.fcgi", _devicePosts);
    }

    [Theory]
    [InlineData("Groups", "groups")]
    [InlineData("Users", "users")]
    [InlineData("Cards", "cards")]
    [InlineData("Devices", "devices")]
    [InlineData("QRCodes", "qrcodes")]
    [InlineData("AccessRules", "access_rules")]
    [InlineData("Config", "config_groups")]
    [InlineData("BiometricTemplates", "templates")]
    public async Task Ambiguous_identity_never_opens_a_record_or_publishes_a_partial_page(string module, string collection)
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var path = "/" + module;
        var page = string.Join(",", Enumerable.Range(1, 100).Select(id => $$"""{"id":{{id}}}"""));
        foreach (var rows in new[] { page + """,{"id":1}""", """{"id":2,"id":1}""", """{"ID":2,"id":1}""", """{"id":1},{"id":"01"}""" })
        {
            _loadResponse = $$"""{"{{collection}}":[{{rows}}]}""";
            var html = WebUtility.HtmlDecode(await Page(client, path));
            Assert.Contains("Consulta indisponível", html);
            Assert.DoesNotContain(path + "/Details/", html);
            Assert.DoesNotContain("rel=\"next\"", html);
            foreach (var action in new[] { "Details", "Edit", "Delete" })
            {
                using var result = await client.GetAsync($"{path}/{action}/1", _token);
                Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
            }
        }

        _loadResponse = $$"""{"{{collection}}":[{{page}},{"id":101}]}""";
        var recovered = await Page(client, path);
        Assert.Contains("rel=\"next\"", recovered);
        Assert.Contains(path + "/Details/100\"", recovered);
        Assert.DoesNotContain(path + "/Details/101\"", recovered);

        _loadResponse = null;
        await Page(client, path + "/Details/1");
        Assert.DoesNotContain("/modify_objects.fcgi", _devicePosts);
        Assert.DoesNotContain("/destroy_objects.fcgi", _devicePosts);
    }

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
        Assert.Contains("Grupo criado com sucesso.", groups);
        Assert.Contains("alert-success", groups);
        Assert.DoesNotContain("Grupo criado com sucesso.", await Page(client, "/Groups"));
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
        Func<Task>? delayValidation, string delayAt, string? loseResponseAt, Func<string?> loadResponse) : HttpMessageHandler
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
            var arrival = runtime.BeginRequest(uri.AbsolutePath, context.Request.Query);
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
            var scenario = await ControlIdDeviceStub::StubScenarioResponder.TryCreateAsync(context, arrival.Scenario, uri.AbsolutePath);
            if (delayValidation != null && uri.AbsolutePath == delayAt)
                await delayValidation().WaitAsync(cancellationToken);
            var result = scenario ?? Router.Route(context.Request, uri.AbsolutePath, json, arrival);
            await result.ExecuteAsync(context);
            if (uri.AbsolutePath == loseResponseAt)
            {
                if (loseResponseAt == "/destroy_objects.fcgi")
                    throw new InvalidOperationException("private-transport-marker");
                throw new HttpRequestException("private-transport-marker");
            }
            var content = new ByteArrayContent(uri.AbsolutePath == "/load_objects.fcgi" && loadResponse() is string responseBody
                ? System.Text.Encoding.UTF8.GetBytes(responseBody)
                : output.ToArray());
            content.Headers.TryAddWithoutValidation("Content-Type", context.Response.ContentType);
            return new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode) { Content = content };
        }
    }
}
