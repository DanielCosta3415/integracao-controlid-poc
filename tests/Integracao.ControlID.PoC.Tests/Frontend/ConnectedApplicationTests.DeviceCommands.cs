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
    [InlineData("/Hardware/RelayAction", "/Hardware/RelayAction", "/Hardware/Status", "Confira o estado da saída")]
    [InlineData("/RemoteActions", "/RemoteActions/Execute", "/RemoteActions", "Confira a porta antes de repetir")]
    [InlineData("/Catra", "/Catra/Open", "/Catra", "Confira a catraca e os eventos")]
    [InlineData("/OfficialApi/Invoke/execute-actions", "/OfficialApi/Invoke", null, "Comando não confirmado")]
    public async Task Device_refusal_with_http_200_never_confirms_or_repeats_action(
        string page, string path, string? redirect, string warning)
    {
        const string endpoint = "/execute_actions.fcgi";
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        using var app = WithDevice(factory, runtime);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var html = await Page(client, page);
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(html)
        };
        switch (path)
        {
            case "/Hardware/RelayAction":
                fields["DoorNumber"] = "1";
                break;
            case "/RemoteActions/Execute":
                fields["Action"] = "open_door";
                fields["Door"] = "1";
                break;
            case "/Catra/Open":
                fields["ActionType"] = "relay";
                fields["Relay"] = "1";
                break;
            default:
                fields["EndpointId"] = "execute-actions";
                fields["DeviceAddress"] = "http://127.0.0.1:6600";
                fields["RequestBody"] = """{"actions":[{"action":"door","parameters":"door=1"}]}""";
                break;
        }
        runtime.ConfigureScenario("error-envelope", endpoint: endpoint);
        using var response = await client.PostAsync(path, new FormUrlEncodedContent(fields), _token);
        if (redirect == null)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            html = await response.Content.ReadAsStringAsync(_token);
            Assert.Contains("data-invocation-success=\"false\"", html);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal(redirect, response.Headers.Location!.OriginalString);
            html = await Page(client, redirect);
        }
        Assert.Contains(warning, WebUtility.HtmlDecode(html));
        Assert.Single(_devicePosts, post => post == endpoint);
    }

    [Theory]
    [InlineData("7", false, "A API respondeu ao comando.")]
    [InlineData("7", true, "Confira o estado da saída antes de repetir.")]
    [InlineData("0", false, "Número de porta inválido.")]
    [InlineData("-1", false, "Número de porta inválido.")]
    [InlineData("", false, "Parâmetros inválidos")]
    [InlineData("porta", false, "Parâmetros inválidos")]
    [InlineData("2147483648", false, "Parâmetros inválidos")]
    public async Task Relay_posts_only_the_selected_door_once_and_reports_the_outcome(string door, bool lost, string message)
    {
        const string path = "/Hardware/RelayAction";
        const string endpoint = "/execute_actions.fcgi";
        using var factory = new PocWebApplicationFactory();
        var commands = new List<byte[]>();
        using var app = WithDevice(factory, new Stub(), (request, bytes) =>
        {
            if (request.Path == endpoint)
                commands.Add(bytes);
        }, loseResponseAt: lost ? endpoint : null);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var form = PostForm(await Page(client, path), path);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(form),
            ["DoorNumber"] = door
        });
        using var response = await client.PostAsync(path, body, _token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Hardware/Status", response.Headers.Location!.OriginalString);
        var html = WebUtility.HtmlDecode(await Page(client, "/Hardware/Status"));
        Assert.Contains(message, html);
        Assert.DoesNotContain("private-transport-marker", html);
        if (lost || door != "7")
            Assert.DoesNotContain("A API respondeu ao comando.", html);
        if (door != "7")
        {
            Assert.Empty(commands);
            return;
        }
        var expected = JsonNode.Parse("""{"actions":[{"action":"door","parameters":"door=7"}]}""");
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(Assert.Single(commands))));
    }

    [Theory]
    [InlineData("Get")]
    [InlineData("Set")]
    public async Task Malformed_configuration_never_reaches_device(string operation)
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var path = $"/Config/{operation}Official";
        var form = PostForm(await Page(client, "/Config/Official"), path);
        _devicePosts.Clear();
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(form),
            [$"{operation}Payload"] = """{"general":"""
        });
        using var response = await client.PostAsync(path, body, _token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(_token));
        Assert.Contains($"JSON inválido em {operation}Payload", html);
        Assert.DoesNotContain("/get_configuration.fcgi", _devicePosts);
        Assert.DoesNotContain("/set_configuration.fcgi", _devicePosts);
    }
}
