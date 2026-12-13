extern alias ControlIdDeviceStub;

using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Stub = ControlIdDeviceStub::StubRuntimeState;
using Router = ControlIdDeviceStub::StubEndpointRouter;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class ConnectedApplicationTests
{
    private readonly CancellationToken _token = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Administrator_ConnectsToSyntheticDevice_AndNavigatesProtectedModules()
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddHttpClient(OfficialApiInvokerService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(sp => new DeviceHandler(runtime, sp))));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var anonymous = await client.GetAsync("/Groups", _token);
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
        await Post(client, "/", "/Home/ConnectToDevice", new()
        {
            ["Scheme"] = "http",
            ["Host"] = "127.0.0.1",
            ["Port"] = "6600"
        });
        await Post(client, "/Auth/Login", "/Auth/Login", login);
        foreach (var module in new[] { "Home", "Auth/Status", "Groups", "Users", "Cards", "AccessLogs",
            "AccessRules", "BiometricTemplates", "ChangeLogs", "Devices", "Config", "Catra", "Logo",
            "Media", "OfficialApi", "OfficialEvents", "OfficialObjects", "OperationModes", "Privacy",
            "ProductSpecific", "PushCenter", "QRCodes", "RemoteActions", "Workspace", "DocumentedFeatures" })
        {
            var html = await Page(client, "/" + module);
            Assert.Contains("id=\"mainContent\"", html);
            Assert.Contains("<h1", html);
            Assert.DoesNotContain(runtime.Device.Session, html);
            Assert.DoesNotContain(password, html);
        }

        using var rejected = await client.PostAsync("/Groups/Create", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Name"] = "ForbiddenGroup"
        }), _token);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        await Post(client, "/Groups/Create", "/Groups/Create", new() { ["Name"] = "SyntheticGroup" });
        var groups = await Page(client, "/Groups");
        Assert.Contains("SyntheticGroup", groups);
        Assert.DoesNotContain("ForbiddenGroup", groups);
        await Post(client, "/", "/Auth/LocalLogout", new());
        using var loggedOut = await client.GetAsync("/Groups", _token);
        Assert.Equal(HttpStatusCode.Redirect, loggedOut.StatusCode);
        Assert.Contains("/Auth/LocalLogin", loggedOut.Headers.Location!.AbsolutePath);
    }

    private async Task<string> Page(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, _token);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {response.StatusCode}");
        return await response.Content.ReadAsStringAsync(_token);
    }

    private async Task Post(HttpClient client, string form, string path, Dictionary<string, string> fields)
    {
        var html = await Page(client, form);
        var match = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""");
        Assert.True(match.Success, form);
        fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(match.Groups[1].Value);
        using var response = await client.PostAsync(path, new FormUrlEncodedContent(fields), _token);
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, $"{path}: {response.StatusCode}");
    }

    private sealed class DeviceHandler(Stub runtime, IServiceProvider services) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.Equal("127.0.0.1", uri.Host);
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Path = uri.AbsolutePath;
            context.Request.Method = request.Method.Method;
            context.Request.QueryString = new QueryString(uri.Query);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var json = string.IsNullOrEmpty(body) ? null : JsonNode.Parse(body);
            using var output = new MemoryStream();
            context.Response.Body = output;
            await Router.Route(context.Request, uri.AbsolutePath, json, runtime, runtime.Device).ExecuteAsync(context);
            var content = new ByteArrayContent(output.ToArray());
            content.Headers.TryAddWithoutValidation("Content-Type", context.Response.ContentType);
            return new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode) { Content = content };
        }
    }
}
