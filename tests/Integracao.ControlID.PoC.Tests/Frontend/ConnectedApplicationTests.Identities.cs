extern alias ControlIdDeviceStub;

using System.Net;
using System.Text.Json.Nodes;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Stub = ControlIdDeviceStub::StubRuntimeState;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class ConnectedApplicationTests
{
    [Theory]
    [InlineData("Groups", "groups")]
    [InlineData("Users", "users")]
    [InlineData("Devices", "devices")]
    [InlineData("Cards", "cards")]
    [InlineData("QRCodes", "qrcodes")]
    [InlineData("AccessRules", "access_rules")]
    [InlineData("Config", "config_groups")]
    [InlineData("BiometricTemplates", "templates")]
    public async Task Edit_requires_consistent_identity_and_preserves_the_target(string module, string collection)
    {
        using var factory = new PocWebApplicationFactory();
        var targets = new List<long>();
        using var app = WithDevice(factory, new Stub(), (request, bytes) =>
        {
            if (request.Path != "/modify_objects.fcgi")
                return;
            var payload = JsonNode.Parse(bytes)!;
            Assert.Equal(collection, payload["object"]!.GetValue<string>());
            targets.Add(payload["where"]![collection]!["id"]!.GetValue<long>());
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var path = $"/{module}/Edit";
        var form = PostForm(await Page(client, path + "/1"), path + "/1");
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(form),
            ["Name"] = "SyntheticChange",
            ["Registration"] = "U-99",
            ["UserTypeId"] = "1",
            ["Ip"] = "192.0.2.31",
            ["Type"] = "1",
            ["Priority"] = "37",
            ["UserId"] = "1",
            ["Value"] = "123",
            ["Status"] = "active",
            ["Group"] = "general",
            ["Key"] = "show_logo",
            ["FingerPosition"] = "4",
            ["Template"] = "c3ludGhldGlj"
        };
        async Task<HttpStatusCode> Submit(string suffix, params string[] ids)
        {
            using var content = new FormUrlEncodedContent(fields.Concat(ids.Select(id => KeyValuePair.Create("Id", id))));
            using var response = await client.PostAsync(path + suffix, content, _token);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1", "2"));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1?id=2", "1"));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1?model.Id=2", "1"));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1?model.Id%5B%5D=2", "1"));
        using var aliases = new FormUrlEncodedContent(fields.Concat(new[]
        {
            KeyValuePair.Create("model[Id]", "1"),
            KeyValuePair.Create("model[Id]", "2")
        }));
        using var rejected = await client.PostAsync(path + "/1", aliases, _token);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1", "1", ""));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1", "invalid"));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit(""));
        Assert.DoesNotContain("/modify_objects.fcgi", _devicePosts);
        Assert.Equal(HttpStatusCode.Redirect, await Submit("/1", "1"));
        Assert.Equal(1, Assert.Single(targets));
    }

    [Fact]
    public async Task Edit_changes_only_the_selected_group_when_another_group_exists()
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        runtime.Device.CreateObjects(JsonNode.Parse("""{"object":"groups","values":[{"id":37,"name":"BeforeEdit"}]}"""));
        using var app = WithDevice(factory, runtime);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        const string path = "/Groups/Edit/37";
        var form = PostForm(await Page(client, path), path);
        Assert.Contains("BeforeEdit", form);
        using var fields = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(form),
            ["Id"] = "37",
            ["Name"] = "AfterEdit"
        });
        using var response = await client.PostAsync(FormAction(form), fields, _token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("AfterEdit", await Page(client, "/Groups/Details/37"));
        Assert.Contains("Administrators", await Page(client, "/Groups/Details/1"));
        Assert.Single(_devicePosts, post => post == "/modify_objects.fcgi");
    }

    [Fact]
    public async Task Edit_with_valid_identity_and_invalid_name_redisplays_the_field_error()
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        const string path = "/Groups/Edit/1";
        using var fields = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(PostForm(await Page(client, path), path)),
            ["Id"] = "1",
            ["Name"] = ""
        });
        using var response = await client.PostAsync(path, fields, _token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Nome do grupo obrigatório.", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(_token)));
        Assert.DoesNotContain("/modify_objects.fcgi", _devicePosts);
    }

    [Theory]
    [InlineData("Users", "/destroy_objects.fcgi")]
    [InlineData("Groups", "/destroy_objects.fcgi")]
    [InlineData("AccessRules", "/destroy_objects.fcgi")]
    [InlineData("Devices", "/destroy_objects.fcgi")]
    [InlineData("Cards", "/destroy_objects.fcgi")]
    [InlineData("QRCodes", "/destroy_objects.fcgi")]
    [InlineData("BiometricTemplates", "/destroy_objects.fcgi")]
    [InlineData("Config", "/destroy_objects.fcgi")]
    [InlineData("Catra", "/destroy_objects.fcgi")]
    [InlineData("Media", "/user_destroy_image.fcgi")]
    [InlineData("Logo", "/logo_destroy.fcgi")]
    public async Task Delete_requires_one_consistent_identity_before_contacting_device(string module, string endpoint)
    {
        using var factory = new PocWebApplicationFactory();
        var sentIds = new List<long>();
        using var app = WithDevice(factory, new Stub(), (request, bytes) =>
        {
            if (request.Path != endpoint)
                return;
            if (module == "Logo")
            {
                sentIds.Add(long.Parse(request.Query["id"].ToString()));
                return;
            }
            var payload = JsonNode.Parse(bytes)!;
            var key = module == "Media" ? payload["user_id"] : payload["where"]![payload["object"]!.GetValue<string>()]!["id"];
            sentIds.Add(key!.GetValue<long>());
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var path = $"/{module}/Delete";
        var preview = await Page(client, path + "/1");
        var token = AntiforgeryToken(PostForm(preview, path + "/1"));
        async Task<HttpStatusCode> Submit(string suffix, params string[] ids)
        {
            var fields = ids.Select(id => KeyValuePair.Create("Id", id))
                .Append(KeyValuePair.Create("__RequestVerificationToken", token));
            using var content = new FormUrlEncodedContent(fields);
            using var response = await client.PostAsync(path + suffix, content, _token);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await Submit(""));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/invalid"));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1", "2"));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1?id=2"));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1", "1", "2"));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1", "1", ""));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1?id=1&id="));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1?id=invalid"));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit("/1?Id%5B0%5D=2"));
        using var array = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Id[]"] = "2"
        });
        using var rejected = await client.PostAsync(path + "/1", array, _token);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.DoesNotContain(endpoint, _devicePosts);
        Assert.Contains("equipamento", WebUtility.HtmlDecode(preview));
        Assert.DoesNotContain("base local", preview);
        Assert.Equal(HttpStatusCode.Redirect, await Submit("/1?id=1", "1"));
        Assert.Single(_devicePosts, post => post == endpoint);
        Assert.Equal(1L, Assert.Single(sentIds));
        Assert.Contains("com sucesso", WebUtility.HtmlDecode(await Page(client, "/" + module)));
    }

    [Fact]
    public async Task Delete_preserves_explicit_form_query_and_route_ids()
    {
        using var factory = new PocWebApplicationFactory();
        var ids = new List<long>();
        using var app = WithDevice(factory, new Stub(), (request, bytes) =>
        {
            if (request.Path == "/destroy_objects.fcgi")
                ids.Add(JsonNode.Parse(bytes)!["where"]!["groups"]!["id"]!.GetValue<long>());
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        const string path = "/Groups/Delete";
        var token = AntiforgeryToken(PostForm(await Page(client, path + "/1"), path + "/1"));
        using var fields = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Id"] = "7"
        });
        using var form = await client.PostAsync(path, fields, _token);
        Assert.Equal(HttpStatusCode.Redirect, form.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, path + "?id=8");
        request.Headers.Add("RequestVerificationToken", token);
        using var query = await client.SendAsync(request, _token);
        Assert.Equal(HttpStatusCode.Redirect, query.StatusCode);
        using var tokenOnly = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token
        });
        using var route = await client.PostAsync(path + "/1", tokenOnly, _token);
        Assert.Equal(HttpStatusCode.Redirect, route.StatusCode);
        Assert.Equal(new long[] { 7, 8, 1 }, ids);
    }

    [Theory]
    [InlineData("AccessLogs", "access_logs")]
    [InlineData("ChangeLogs", "change_logs")]
    [InlineData("Catra", "catra_events")]
    [InlineData("Users", "users")]
    [InlineData("Config", "config_groups")]
    public async Task Unidentified_rows_never_borrow_the_actions_of_an_explicit_zero(string module, string collection)
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var path = "/" + module;
        _loadResponse = $$"""{"{{collection}}":[{},{"id":null},{"id":0},{"id":7}]}""";
        var html = WebUtility.HtmlDecode(await Page(client, path));
        Assert.Equal(2, html.Split("Sem ID").Length - 1);
        Assert.Equal(2, html.Split("Ações indisponíveis").Length - 1);
        Assert.Equal(1, html.Split(path + "/Details/0\"").Length - 1);
        Assert.Contains(path + "/Details/7\"", html);
        if (module is "Users" or "Config" or "Catra")
            Assert.Equal(1, html.Split(path + "/Delete/0\"").Length - 1);
    }
}
