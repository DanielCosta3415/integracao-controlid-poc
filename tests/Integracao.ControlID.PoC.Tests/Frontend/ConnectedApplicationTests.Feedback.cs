extern alias ControlIdDeviceStub;

using System.Net;
using Integracao.ControlID.PoC.Services.Navigation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Mvc.ViewFeatures.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Stub = ControlIdDeviceStub::StubRuntimeState;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class ConnectedApplicationTests
{
    private sealed class FailingFeedbackSerializer : TempDataSerializer
    {
        public int Attempts { get; private set; }

        public override byte[] Serialize(IDictionary<string, object> values)
        {
            Attempts++;
            throw new IOException("private-fixture-marker");
        }

        public override IDictionary<string, object> Deserialize(byte[] value) =>
            throw new InvalidOperationException("No cookie should have been written.");
    }

    [Fact]
    public void Failed_replacement_expires_the_previous_protected_cookie_without_replaying_its_notice()
    {
        using var factory = new PocWebApplicationFactory();
        var services = factory.Services;
        var context = new DefaultHttpContext();
        var original = services.GetRequiredService<ITempDataProvider>();
        original.SaveTempData(context, new Dictionary<string, object?> { ["StatusMessage"] = "previous-notice" });
        var cookie = SetCookieHeaderValue.Parse(Assert.Single(context.Response.Headers.SetCookie)!);
        var client = new CookieContainer();
        var origin = new Uri("https://localhost/");
        client.SetCookies(origin, cookie.ToString());
        var next = new DefaultHttpContext();
        next.Request.Headers.Cookie = client.GetCookieHeader(origin);
        Assert.Equal("previous-notice", original.LoadTempData(next)["StatusMessage"]);

        var failing = ActivatorUtilities.CreateInstance<CookieTempDataProvider>(services, new FailingFeedbackSerializer());
        var provider = ActivatorUtilities.CreateInstance<StatusTempDataProvider>(services, failing);
        provider.SaveTempData(next, new Dictionary<string, object?> { ["StatusMessage"] = "replacement" });
        var deletion = SetCookieHeaderValue.Parse(Assert.Single(next.Response.Headers.SetCookie)!);
        Assert.Equal(cookie.Name, deletion.Name);
        Assert.Equal(cookie.Path, deletion.Path);
        Assert.True(deletion.Expires <= DateTimeOffset.UnixEpoch);
        Assert.True(string.IsNullOrEmpty(deletion.Value.Value));
        client.SetCookies(origin, deletion.ToString());
        var followUp = new DefaultHttpContext();
        followUp.Request.Headers.Cookie = client.GetCookieHeader(origin);
        Assert.False(followUp.Request.Cookies.ContainsKey(cookie.Name.ToString()));
        Assert.Empty(original.LoadTempData(followUp));
    }

    [Fact]
    public async Task Persistent_feedback_read_failure_blocks_each_login_before_network_io()
    {
        using var factory = new PocWebApplicationFactory();
        using var device = WithDevice(factory, new Stub());
        var failures = new UnavailableLoginFeedback();
        using var app = device.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<ITempDataProvider>(failures)));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var password = await ConnectAdministratorAsync(client);
        _devicePosts.Clear();
        failures.Unavailable = true;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = AntiforgeryToken(PostForm(await Page(client, "/Auth/Login"), "/Auth/Login"));
            using var response = await client.PostAsync("/Auth/Login", new FormUrlEncodedContent(
                new Dictionary<string, string> { ["Username"] = "fixture", ["Password"] = password, ["__RequestVerificationToken"] = token }), _token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(_token));
            Assert.Contains("Erro ao autenticar", html);
            Assert.DoesNotContain("private-fixture-marker", html);
            Assert.DoesNotContain(password, html);
        }
        Assert.Empty(_devicePosts);
        Assert.Contains("Sessão em contexto", WebUtility.HtmlDecode(await Page(client, "/Session/Status")));
    }

    private sealed class UnavailableLoginFeedback : ITempDataProvider
    {
        public bool Unavailable { get; set; }

        public IDictionary<string, object?> LoadTempData(HttpContext context) =>
            Unavailable && HttpMethods.IsPost(context.Request.Method)
                ? throw new IOException("private-fixture-marker")
                : new Dictionary<string, object?>();

        public void SaveTempData(HttpContext context, IDictionary<string, object?> values) { }
    }

    [Fact]
    public async Task Persistent_feedback_write_failure_preserves_session_results_without_repeating_device_calls()
    {
        var serializer = new FailingFeedbackSerializer();
        using var factory = new PocWebApplicationFactory();
        using var device = WithDevice(factory, new Stub());
        using var app = device.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<TempDataSerializer>(serializer)));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        Assert.Equal(3, serializer.Attempts);
        Assert.Single(_devicePosts, path => path == "/login.fcgi");
        const string status = "/Session/Status";
        Assert.Contains("Sessão em contexto", WebUtility.HtmlDecode(await Page(client, status)));
        _devicePosts.Clear();
        await Post(client, status, "/Session/Validate", new());
        Assert.Equal(4, serializer.Attempts);
        Assert.Equal("/session_is_valid.fcgi", Assert.Single(_devicePosts));
        await Post(client, "/Auth/Status", "/Auth/Logout", new());
        Assert.Equal(5, serializer.Attempts);
        Assert.Single(_devicePosts, path => path == "/logout.fcgi");
        var html = WebUtility.HtmlDecode(await Page(client, status));
        Assert.Contains("Sessão ausente", html);
        Assert.DoesNotContain("private-fixture-marker", html);
        Assert.Contains("Healthy", await Page(client, "/health/details"));
    }
}
