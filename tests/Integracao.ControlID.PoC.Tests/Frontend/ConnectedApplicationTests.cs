extern alias ControlIdDeviceStub;

using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Push;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Hosting;
using Stub = ControlIdDeviceStub::StubRuntimeState;
using Router = ControlIdDeviceStub::StubEndpointRouter;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class ConnectedApplicationTests
{
    private readonly CancellationToken _token = TestContext.Current.CancellationToken;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _devicePosts = new();

    private WebApplicationFactory<Program> WithDevice(PocWebApplicationFactory factory, Stub runtime,
        Action<HttpRequest, byte[]>? observe = null, Func<Task>? delayValidation = null, string? loseResponseAt = null) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddHttpClient(OfficialApiInvokerService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(sp => new DeviceHandler(runtime, sp, _devicePosts, observe, delayValidation, loseResponseAt))));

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

    [Theory]
    [InlineData("/Groups/Create", "/create_objects.fcgi")]
    [InlineData("/Groups/Edit/1", "/modify_objects.fcgi")]
    [InlineData("/Groups/Delete/1", "/destroy_objects.fcgi")]
    public async Task Lost_group_acknowledgement_requires_reconciliation_without_replay(string path, string endpoint)
        => await VerifyWriteAsync(path, endpoint, true);

    [Theory]
    [InlineData("/AccessRules/Create", "/create_objects.fcgi", true)]
    [InlineData("/AccessRules/Edit/1", "/modify_objects.fcgi", true)]
    [InlineData("/AccessRules/Delete/1", "/destroy_objects.fcgi", true)]
    [InlineData("/AccessRules/Create", "/create_objects.fcgi", false)]
    [InlineData("/AccessRules/Edit/1", "/modify_objects.fcgi", false)]
    [InlineData("/AccessRules/Delete/1", "/destroy_objects.fcgi", false)]
    public async Task Rule_write_reports_confirmation_once_and_preserves_other_rules(string path, string endpoint, bool lost)
        => await VerifyWriteAsync(path, endpoint, lost);

    [Theory]
    [InlineData("/Cards/Create", "/create_objects.fcgi", true)]
    [InlineData("/Cards/Edit/1", "/modify_objects.fcgi", true)]
    [InlineData("/Cards/Delete/1", "/destroy_objects.fcgi", true)]
    [InlineData("/Cards/Create", "/create_objects.fcgi", false)]
    [InlineData("/Cards/Edit/1", "/modify_objects.fcgi", false)]
    [InlineData("/Cards/Delete/1", "/destroy_objects.fcgi", false)]
    public async Task Card_write_reports_confirmation_once_and_preserves_other_cards(string path, string endpoint, bool lost)
        => await VerifyWriteAsync(path, endpoint, lost);

    [Theory]
    [InlineData("/QRCodes/Create", "/create_objects.fcgi", true)]
    [InlineData("/QRCodes/Edit/1", "/modify_objects.fcgi", true)]
    [InlineData("/QRCodes/Delete/1", "/destroy_objects.fcgi", true)]
    [InlineData("/QRCodes/Create", "/create_objects.fcgi", false)]
    [InlineData("/QRCodes/Edit/1", "/modify_objects.fcgi", false)]
    [InlineData("/QRCodes/Delete/1", "/destroy_objects.fcgi", false)]
    public Task Qr_write_reports_confirmation_once_and_preserves_other_codes(string path, string endpoint, bool lost)
        => VerifyWriteAsync(path, endpoint, lost);

    private async Task VerifyWriteAsync(string path, string endpoint, bool lost)
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        var index = "/" + path.Split('/')[1];
        var (original, warning, sentinel) = index switch
        {
            "/AccessRules" => ("Office Hours", "Confira a lista de regras de acesso antes de repetir",
                """{"object":"access_rules","values":[{"name":"SyntheticSentinel","type":0,"priority":1}]}"""),
            "/QRCodes" => ("QR-CODE-1", "Confira a lista de QR Codes antes de repetir",
                """{"object":"qrcodes","values":[{"value":"SyntheticSentinel","user_id":1}]}"""),
            "/Cards" => ("1234567890", "verifique antes de repetir",
                """{"object":"cards","values":[{"value":"SyntheticSentinel","user_id":1,"type":1}]}"""),
            _ => ("Administrators", "Confira a lista de grupos antes de repetir",
                """{"object":"groups","values":[{"name":"SyntheticSentinel"}]}""")
        };
        runtime.Device.CreateObjects(JsonNode.Parse(sentinel));
        var log = new RecordingLog<OfficialApiInvokerService>(LogLevel.Error);
        var cards = new RecordingLog<CardsController>(LogLevel.Error);
        var qr = new RecordingLog<QRCodesController>(LogLevel.Error);
        var rules = new RecordingLog<AccessRulesController>(LogLevel.Error);
        var groups = new RecordingLog<GroupsController>(LogLevel.Error);
        using var device = WithDevice(factory, runtime, loseResponseAt: lost ? endpoint : null);
        using var app = device.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<ILogger<OfficialApiInvokerService>>(log)
                .AddSingleton<ILogger<CardsController>>(cards)
                .AddSingleton<ILogger<QRCodesController>>(qr)
                .AddSingleton<ILogger<AccessRulesController>>(rules)
                .AddSingleton<ILogger<GroupsController>>(groups)));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var form = PostForm(await Page(client, path), path);
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(form)
        };
        if (endpoint != "/destroy_objects.fcgi")
            fields[index is "/Cards" or "/QRCodes" ? "Value" : "Name"] = "SyntheticChange";
        if (index == "/QRCodes" && endpoint != "/destroy_objects.fcgi")
            fields["UserId"] = "1";
        if (index == "/Cards" && endpoint != "/destroy_objects.fcgi")
        {
            if (endpoint == "/modify_objects.fcgi")
                Assert.Matches("name=\"Type\"[^>]*value=\"1\"", form);
            fields["UserId"] = "1";
            fields["Type"] = "1";
            fields["Status"] = "active";
        }
        if (index == "/AccessRules" && endpoint != "/destroy_objects.fcgi")
        {
            fields["Type"] = "1";
            fields["Priority"] = "37";
        }
        if (endpoint != "/create_objects.fcgi")
            fields["Id"] = "1";
        using var response = await client.PostAsync(FormAction(form), new FormUrlEncodedContent(fields), _token);
        var deleted = endpoint == "/destroy_objects.fcgi";
        Assert.Equal(deleted || !lost ? HttpStatusCode.Redirect : HttpStatusCode.OK, response.StatusCode);
        var listing = await Page(client, index);
        var feedback = WebUtility.HtmlDecode(deleted || !lost ? listing : await response.Content.ReadAsStringAsync(_token));
        Assert.Single(_devicePosts, post => post == endpoint);
        Assert.Contains("SyntheticSentinel", listing);
        Assert.Equal(!deleted, listing.Contains("SyntheticChange", StringComparison.Ordinal));
        Assert.Equal(endpoint == "/create_objects.fcgi", listing.Contains(original, StringComparison.Ordinal));
        if (index == "/AccessRules" && !deleted)
        {
            var row = Assert.Single(listing.Split("</tr>"), part => part.Contains("SyntheticChange"));
            Assert.Contains(">1</span>", row);
            Assert.Contains("<td>37</td>", row);
        }
        var refreshed = await Page(client, index);
        Assert.DoesNotContain(warning, refreshed);
        Assert.DoesNotContain("com sucesso", refreshed);
        Assert.Empty(log.Exceptions);
        Assert.Empty(cards.Exceptions);
        Assert.Empty(rules.Exceptions);
        Assert.Empty(groups.Exceptions);
        Assert.Empty(qr.Exceptions);
        Assert.All(cards.Messages.Concat(rules.Messages).Concat(groups.Messages).Concat(qr.Messages), message =>
        {
            Assert.DoesNotContain("SyntheticChange", message);
            Assert.DoesNotContain("private-transport-marker", message);
            Assert.DoesNotContain(runtime.Device.Session, message);
        });
        if (!lost)
        {
            Assert.Empty(log.Messages);
            Assert.Contains("alert-success", feedback);
            Assert.Contains("com sucesso", feedback);
            Assert.DoesNotContain(warning, feedback);
            return;
        }
        Assert.Contains(warning, feedback);
        Assert.Contains("role=\"alert\"", feedback);
        var entry = Assert.Single(log.Messages);
        Assert.Contains(deleted ? "InvalidOperationException" : "HttpRequestException", entry);
        Assert.DoesNotContain("private-transport-marker", entry);
        Assert.DoesNotContain(runtime.Device.Session, entry);
        Assert.DoesNotContain("private-transport-marker", feedback);
        Assert.DoesNotContain(runtime.Device.Session, feedback);
        Assert.DoesNotContain("com sucesso", feedback);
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
        Func<Task>? delayValidation, string? loseResponseAt) : HttpMessageHandler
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
            if (delayValidation != null && uri.AbsolutePath == "/session_is_valid.fcgi")
                await delayValidation().WaitAsync(cancellationToken);
            var result = scenario ?? Router.Route(context.Request, uri.AbsolutePath, json, arrival);
            await result.ExecuteAsync(context);
            if (uri.AbsolutePath == loseResponseAt)
            {
                if (loseResponseAt == "/destroy_objects.fcgi")
                    throw new InvalidOperationException("private-transport-marker");
                throw new HttpRequestException("private-transport-marker");
            }
            var content = new ByteArrayContent(output.ToArray());
            content.Headers.TryAddWithoutValidation("Content-Type", context.Response.ContentType);
            return new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode) { Content = content };
        }
    }
}
