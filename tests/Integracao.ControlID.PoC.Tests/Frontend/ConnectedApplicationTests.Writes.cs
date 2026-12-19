extern alias ControlIdDeviceStub;

using System.Net;
using System.Text.Json.Nodes;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Stub = ControlIdDeviceStub::StubRuntimeState;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class ConnectedApplicationTests
{
    [Theory]
    [InlineData("/Groups/Create", "/create_objects.fcgi")]
    [InlineData("/Groups/Edit/1", "/modify_objects.fcgi")]
    [InlineData("/Groups/Delete/1", "/destroy_objects.fcgi")]
    public async Task Lost_group_acknowledgement_requires_reconciliation_without_replay(string path, string endpoint)
        => await VerifyWriteAsync(path, endpoint, true);

    [Theory]
    [InlineData("/Groups/Create", "/create_objects.fcgi")]
    [InlineData("/Groups/Edit/1", "/modify_objects.fcgi")]
    [InlineData("/Groups/Delete/1", "/destroy_objects.fcgi")]
    public Task Confirmed_group_write_returns_to_group_list(string path, string endpoint)
        => VerifyWriteAsync(path, endpoint, false);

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

    [Theory]
    [InlineData("/Users/Create", "/create_objects.fcgi", true)]
    [InlineData("/Users/Edit/1", "/modify_objects.fcgi", true)]
    [InlineData("/Users/Delete/1", "/destroy_objects.fcgi", true)]
    [InlineData("/Users/Create", "/create_objects.fcgi", false)]
    [InlineData("/Users/Edit/1", "/modify_objects.fcgi", false)]
    [InlineData("/Users/Delete/1", "/destroy_objects.fcgi", false)]
    [InlineData("/Devices/Create", "/create_objects.fcgi", true)]
    [InlineData("/Devices/Edit/1", "/modify_objects.fcgi", true)]
    [InlineData("/Devices/Delete/1", "/destroy_objects.fcgi", true)]
    [InlineData("/Devices/Create", "/create_objects.fcgi", false)]
    [InlineData("/Devices/Edit/1", "/modify_objects.fcgi", false)]
    [InlineData("/Devices/Delete/1", "/destroy_objects.fcgi", false)]
    public Task User_and_device_writes_show_one_outcome_without_replay(string path, string endpoint, bool lost)
        => VerifyWriteAsync(path, endpoint, lost);

    [Theory]
    [InlineData("/Users/Create", false)]
    [InlineData("/Users/Edit/1", false)]
    [InlineData("/Users/Create", true)]
    [InlineData("/Users/Edit/1", true)]
    public async Task User_preparation_failure_or_invalid_contacts_never_write(string path, bool invalid)
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub(), loseResponseAt: "/user_hash_password.fcgi");
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var form = PostForm(await Page(client, path), path);
        var secret = Guid.NewGuid().ToString("N");
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(form),
            ["Name"] = "SyntheticName",
            ["Registration"] = "U-99",
            ["Email"] = invalid ? "invalid" : "fixture@example.invalid",
            ["Phone"] = invalid ? "invalid" : "5550100",
            ["Password"] = secret
        };
        if (path.Contains("Edit"))
            fields["Id"] = "1";
        using var response = await client.PostAsync(FormAction(form), new FormUrlEncodedContent(fields), _token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(_token));
        Assert.DoesNotContain(secret, html);
        Assert.DoesNotContain("private-transport-marker", html);
        Assert.DoesNotContain(_devicePosts, item => item is "/modify_objects.fcgi" or "/create_objects.fcgi");
        Assert.Equal(invalid ? 0 : 1, _devicePosts.Count(item => item == "/user_hash_password.fcgi"));
        if (invalid)
        {
            Assert.Contains(">E-mail inválido.</span>", html);
            Assert.Contains(">Telefone inválido.</span>", html);
        }
        else
            Assert.Contains("A gravação do usuário não foi enviada.", html);
    }

    [Theory]
    [InlineData("Create", "/create_objects.fcgi", true)]
    [InlineData("Edit/1", "/modify_objects.fcgi", true)]
    [InlineData("Delete/1", "/destroy_objects.fcgi", true)]
    [InlineData("Create", "/create_objects.fcgi", false)]
    [InlineData("Edit/1", "/modify_objects.fcgi", false)]
    [InlineData("Delete/1", "/destroy_objects.fcgi", false)]
    public async Task Biometric_write_reconciles_by_metadata_without_echoing_template(string action, string endpoint, bool lost)
    {
        const string index = "/BiometricTemplates";
        const string sample = "c3ludGhldGljLWJpb21ldHJpYw==";
        const string warning = "Confira a lista de templates antes de repetir";
        var path = $"{index}/{action}";
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        runtime.Device.CreateObjects(JsonNode.Parse(
            """{"object":"templates","values":[{"user_id":1,"finger_position":8,"template":"c2VudGluZWw="}]}"""));
        var log = new RecordingLog<BiometricTemplatesController>(LogLevel.Error);
        using var device = WithDevice(factory, runtime, loseResponseAt: lost ? endpoint : null);
        using var app = device.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<ILogger<BiometricTemplatesController>>(log)));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var form = PostForm(await Page(client, path), path);
        var deleted = endpoint == "/destroy_objects.fcgi";
        var fields = new Dictionary<string, string> { ["__RequestVerificationToken"] = AntiforgeryToken(form) };
        if (action != "Create")
            fields["Id"] = "1";
        if (!deleted)
        {
            fields["UserId"] = "1";
            fields["FingerPosition"] = "4";
            fields["Template"] = sample;
        }
        using var response = await client.PostAsync(FormAction(form), new FormUrlEncodedContent(fields), _token);
        var redirect = !lost || deleted;
        Assert.Equal(redirect ? HttpStatusCode.Redirect : HttpStatusCode.OK, response.StatusCode);
        if (redirect)
            Assert.Equal(index, new Uri(client.BaseAddress!, response.Headers.Location!).AbsolutePath);
        var listing = WebUtility.HtmlDecode(await Page(client, index));
        var feedback = redirect ? listing : WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(_token));
        Assert.Equal(endpoint, Assert.Single(_devicePosts, post =>
            post is "/create_objects.fcgi" or "/modify_objects.fcgi" or "/destroy_objects.fcgi"));
        var records = Assert.IsType<JsonObject>(runtime.Device.LoadObjects(JsonNode.Parse("""{"object":"templates"}""")));
        var rows = records["templates"]!.AsArray();
        Assert.Equal(action == "Create" ? 3 : deleted ? 1 : 2, rows.Count);
        Assert.Contains(rows, row => row!["template"]!.ToString() == "c2VudGluZWw=");
        Assert.Equal(!deleted, rows.Any(row => row!["template"]!.ToString() == sample));
        Assert.Contains("<td>8</td>", listing);
        Assert.Equal(!deleted, listing.Contains("<td>4</td>", StringComparison.Ordinal));
        Assert.DoesNotContain(sample, listing);
        Assert.DoesNotContain(sample, feedback);
        Assert.DoesNotContain("private-transport-marker", feedback);
        Assert.Empty(log.Exceptions);
        Assert.All(log.Messages, message =>
        {
            Assert.DoesNotContain(sample, message);
            Assert.DoesNotContain("private-transport-marker", message);
        });
        Assert.Equal(lost, feedback.Contains(warning, StringComparison.Ordinal));
        Assert.Equal(!lost, feedback.Contains("com sucesso", StringComparison.Ordinal));
        Assert.Contains(lost ? "role=\"alert\"" : "alert-success", feedback);
        var refreshed = WebUtility.HtmlDecode(await Page(client, index));
        Assert.DoesNotContain(warning, refreshed);
        Assert.DoesNotContain("com sucesso", refreshed);
    }

    [Theory]
    [InlineData("Users", "Nenhum usuário")]
    [InlineData("Devices", "Nenhum dispositivo")]
    [InlineData("Cards", "Nenhum cartão")]
    [InlineData("QRCodes", "Nenhum QR Code")]
    [InlineData("Groups", "Nenhum grupo")]
    [InlineData("AccessRules", "Nenhuma regra de acesso")]
    public async Task Catalog_read_failure_never_reports_empty_and_recovers(string module, string empty)
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        using var app = WithDevice(factory, runtime);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var path = "/" + module;
        foreach (var scenario in new[] { "unexpected-json", "empty-success", "truncated-json", "forbidden" })
        {
            runtime.ConfigureScenario(scenario, endpoint: "/load_objects.fcgi");
            var failed = WebUtility.HtmlDecode(await Page(client, path));
            Assert.Contains("Consulta indisponível", failed);
            Assert.DoesNotContain(empty, failed);
            Assert.DoesNotContain(path + "/Delete/", failed);

            runtime.ConfigureScenario("normal");
            var recovered = WebUtility.HtmlDecode(await Page(client, path));
            Assert.Contains(path + "/Details/", recovered);
            Assert.DoesNotContain("Consulta indisponível", recovered);
        }

        var next = WebUtility.HtmlDecode(await Page(client, path + "?page=2"));
        Assert.Contains(empty, next);
        Assert.DoesNotContain("Consulta indisponível", next);
    }

    [Theory]
    [InlineData("empty-success")]
    [InlineData("invalid-json")]
    [InlineData("truncated-json")]
    [InlineData("unexpected-json")]
    [InlineData("wrong-content-type")]
    [InlineData("forbidden")]
    public async Task Biometric_read_failure_is_inconclusive_until_valid_reload(string scenario)
    {
        const string path = "/BiometricTemplates";
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        var log = new RecordingLog<OfficialControlIdApiService>(LogLevel.Warning);
        using var device = WithDevice(factory, runtime);
        using var app = device.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<ILogger<OfficialControlIdApiService>>(log)));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        runtime.ConfigureScenario(scenario, endpoint: "/load_objects.fcgi");
        var failed = WebUtility.HtmlDecode(await Page(client, path));
        Assert.Contains("Consulta indisponível", failed);
        Assert.Contains("Erro ao consultar templates biométricos", failed);
        Assert.DoesNotContain("0 templates", failed);
        Assert.DoesNotContain("Nenhum template", failed);
        Assert.DoesNotContain("/BiometricTemplates/Delete/", failed);
        Assert.Empty(log.Exceptions);
        if (scenario is "invalid-json" or "truncated-json")
            Assert.Contains(log.Messages, message => message.Contains("non-JSON"));

        runtime.ConfigureScenario("normal");
        var recovered = WebUtility.HtmlDecode(await Page(client, path));
        Assert.Contains("/BiometricTemplates/Details/1", recovered);
        Assert.DoesNotContain("Consulta indisponível", recovered);
        Assert.DoesNotContain("/destroy_objects.fcgi", _devicePosts);
    }

    [Fact]
    public async Task Biometric_edit_is_not_cached_and_validation_does_not_return_submitted_content()
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        const string path = "/BiometricTemplates/Edit/1";
        using var denied = await client.GetAsync(path, _token);
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.DoesNotContain("/load_objects.fcgi", _devicePosts);
        await ConnectAdministratorAsync(client);
        using var page = await client.GetAsync(path, _token);
        Assert.True(page.Headers.CacheControl?.NoStore);
        var form = PostForm(await page.Content.ReadAsStringAsync(_token), path);
        const string marker = "synthetic-private-template";
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(form),
            ["Id"] = "1",
            ["UserId"] = "invalid",
            ["Template"] = marker
        };
        using var result = await client.PostAsync(FormAction(form), new FormUrlEncodedContent(fields), _token);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.True(result.Headers.CacheControl?.NoStore);
        var html = WebUtility.HtmlDecode(await result.Content.ReadAsStringAsync(_token));
        Assert.DoesNotContain(marker, html);
        Assert.Contains("field-validation-error", html);
        Assert.DoesNotContain("/modify_objects.fcgi", _devicePosts);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, "clockwise", null)]
    [InlineData("allow", null, null)]
    [InlineData("relay", null, "invalid")]
    [InlineData("collector", null, "3")]
    public async Task Incomplete_turnstile_form_never_defaults_to_a_movement(string? action, string? direction, string? relay)
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var fields = new Dictionary<string, string>();
        if (action != null) fields["ActionType"] = action;
        if (direction != null) fields["AllowDirection"] = direction;
        if (relay != null) fields["Relay"] = relay;
        await Post(client, "/Catra", "/Catra/Open", fields);
        Assert.DoesNotContain("/execute_actions.fcgi", _devicePosts);
        Assert.Contains("Comando não enviado", WebUtility.HtmlDecode(await Page(client, "/Catra")));
    }

    [Theory]
    [InlineData("/Catra", "/Catra/Open", "/execute_actions.fcgi", true)]
    [InlineData("/Catra", "/Catra/Open", "/execute_actions.fcgi", false)]
    [InlineData("/Catra", "/Catra/Delete/1", "/destroy_objects.fcgi", true)]
    [InlineData("/Catra", "/Catra/Delete/1", "/destroy_objects.fcgi", false)]
    [InlineData("/Logo", "/Logo/Delete/1", "/logo_destroy.fcgi", true)]
    [InlineData("/Logo", "/Logo/Delete/1", "/logo_destroy.fcgi", false)]
    public async Task Peripheral_write_shows_one_outcome_without_replay(string index, string path, string endpoint, bool lost)
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub(), loseResponseAt: lost ? endpoint : null);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var movement = path == "/Catra/Open";
        var fields = movement
            ? new Dictionary<string, string> { ["ActionType"] = "allow", ["AllowDirection"] = "clockwise" }
            : new Dictionary<string, string> { ["Id"] = "1" };
        await Post(client, movement ? index : path, path, fields);
        var html = WebUtility.HtmlDecode(await Page(client, index));
        Assert.Contains(lost ? "antes de repetir" : "com sucesso", html);
        Assert.DoesNotContain(lost ? "com sucesso" : "antes de repetir", html);
        Assert.DoesNotContain("private-transport-marker", html);
        var refreshed = WebUtility.HtmlDecode(await Page(client, index));
        Assert.DoesNotContain("antes de repetir", refreshed);
        Assert.DoesNotContain("com sucesso", refreshed);
        Assert.Single(_devicePosts, post => post == endpoint);
    }

    private async Task VerifyWriteAsync(string path, string endpoint, bool lost)
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        var index = "/" + path.Split('/')[1];
        var (original, warning, sentinel) = index switch
        {
            "/Users" => ("Ada Lovelace", "Confira a lista de usuários antes de repetir",
                """{"object":"users","values":[{"name":"SyntheticSentinel","registration":"S-99"}]}"""),
            "/Devices" => ("Front Door", "Confira a lista de dispositivos antes de repetir",
                """{"object":"devices","values":[{"name":"SyntheticSentinel","ip":"192.0.2.30"}]}"""),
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
        var users = new RecordingLog<UsersController>(LogLevel.Error);
        var devices = new RecordingLog<DevicesController>(LogLevel.Error);
        var cards = new RecordingLog<CardsController>(LogLevel.Error);
        var qr = new RecordingLog<QRCodesController>(LogLevel.Error);
        var rules = new RecordingLog<AccessRulesController>(LogLevel.Error);
        var groups = new RecordingLog<GroupsController>(LogLevel.Error);
        using var device = WithDevice(factory, runtime, loseResponseAt: lost ? endpoint : null);
        using var app = device.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<ILogger<OfficialApiInvokerService>>(log)
                .AddSingleton<ILogger<UsersController>>(users)
                .AddSingleton<ILogger<DevicesController>>(devices)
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
        if (index == "/Users" && endpoint != "/destroy_objects.fcgi")
        {
            fields["Registration"] = "U-99";
            fields["Email"] = fields["Phone"] = fields["Password"] = fields["Status"] = "";
            fields["UserTypeId"] = "1";
        }
        if (index == "/Devices" && endpoint != "/destroy_objects.fcgi")
        {
            fields["Ip"] = "192.0.2.31";
            fields["Firmware"] = fields["SerialNumber"] = fields["Status"] = fields["Description"] = "";
        }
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
        if (response.StatusCode == HttpStatusCode.Redirect)
            Assert.Equal(index, new Uri(client.BaseAddress!, response.Headers.Location!).AbsolutePath);
        var listing = await Page(client, index);
        var feedback = WebUtility.HtmlDecode(deleted || !lost ? listing : await response.Content.ReadAsStringAsync(_token));
        Assert.Equal(endpoint, Assert.Single(_devicePosts, post =>
            post is "/create_objects.fcgi" or "/modify_objects.fcgi" or "/destroy_objects.fcgi"));
        Assert.Contains("SyntheticSentinel", listing);
        Assert.Equal(!deleted, listing.Contains("SyntheticChange", StringComparison.Ordinal));
        Assert.Equal(endpoint == "/create_objects.fcgi", listing.Contains(original, StringComparison.Ordinal));
        if (!deleted && index is "/Users" or "/Devices")
        {
            var row = Assert.Single(listing.Split("</tr>"), part => part.Contains("SyntheticChange"));
            Assert.Contains(index == "/Users" ? "U-99" : "192.0.2.31", row);
        }
        if (index == "/AccessRules" && !deleted)
        {
            var row = Assert.Single(listing.Split("</tr>"), part => part.Contains("SyntheticChange"));
            Assert.Contains(">1</span>", row);
            Assert.Contains("<td>37</td>", row);
        }
        var refreshed = WebUtility.HtmlDecode(await Page(client, index));
        Assert.DoesNotContain(warning, refreshed);
        Assert.DoesNotContain("com sucesso", refreshed);
        Assert.Empty(log.Exceptions);
        Assert.Empty(cards.Exceptions);
        Assert.Empty(rules.Exceptions);
        Assert.Empty(groups.Exceptions);
        Assert.Empty(qr.Exceptions);
        Assert.Empty(users.Exceptions);
        Assert.Empty(devices.Exceptions);
        Assert.All(users.Messages.Concat(devices.Messages).Concat(cards.Messages).Concat(rules.Messages).Concat(groups.Messages).Concat(qr.Messages), message =>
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
}
