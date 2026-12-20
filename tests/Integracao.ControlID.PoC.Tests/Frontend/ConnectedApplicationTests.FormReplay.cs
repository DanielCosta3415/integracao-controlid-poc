extern alias ControlIdDeviceStub;

using System.Net;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc.Testing;
using Stub = ControlIdDeviceStub::StubRuntimeState;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class ConnectedApplicationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("future-command")]
    [InlineData("login")]
    [InlineData("reboot")]
    [InlineData("destroy-objects")]
    public void FormReplay_catalog_never_exempts_unknown_or_mutating_commands(string? id)
    {
        var action = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        var arguments = new Dictionary<string, object?>();
        if (id != null)
            arguments["model"] = new ViewModels.OfficialApi.OfficialApiInvokeViewModel { EndpointId = id };
        var executing = new ActionExecutingContext(action, [], arguments, new object());
        new CatalogSubmissionAttribute().OnActionExecuting(executing);
        Assert.IsType<BadRequestResult>(executing.Result);
    }

    [Theory]
    [InlineData("execute-actions", "/execute_actions.fcgi", false)]
    [InlineData("create-objects", "/create_objects.fcgi", true)]
    [InlineData("set-configuration", "/set_configuration.fcgi", false)]
    public async Task FormReplay_manual_catalog_allows_reads_but_reserves_commands(string id, string endpoint, bool lost)
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub(), loseResponseAt: lost ? endpoint : null);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        const string path = "/OfficialApi/Invoke";
        var html = await Page(client, $"{path}/{id}");
        var token = AntiforgeryToken(html);
        Task<HttpResponseMessage> Submit(string operation, string body) =>
            client.PostAsync(path, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["EndpointId"] = operation,
                ["DeviceAddress"] = "http://127.0.0.1:6600",
                ["RequestBody"] = body,
                ["__RequestVerificationToken"] = token
            }), _token);
        _devicePosts.Clear();
        for (var i = 0; i < 2; i++)
        {
            using var read = await Submit("LOAD-OBJECTS", """{"object":"groups"}""");
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }
        Assert.Equal(2, _devicePosts.Count(call => call == "/load_objects.fcgi"));
        var payload = id switch
        {
            "execute-actions" => """{"actions":[{"action":"door","parameters":"door=1"}]}""",
            "create-objects" => """{"object":"groups","values":[{"name":"SyntheticGroup"}]}""",
            _ => """{"general":{"name":"SyntheticDevice"}}"""
        };
        using var first = await Submit(id, payload);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Single(_devicePosts, call => call == endpoint);
        using var repeat = await Submit(id.ToUpperInvariant(), payload);
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
        Assert.True(repeat.Headers.CacheControl?.NoStore);
        Assert.Single(_devicePosts, call => call == endpoint);
        token = AntiforgeryToken(await first.Content.ReadAsStringAsync(_token));
        using var next = await Submit(id, payload);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.Equal(2, _devicePosts.Count(call => call == endpoint));
    }

    [Theory]
    [InlineData("/OperationModes/ApplyPro")]
    [InlineData("/OperationModes/ApplyEnterprise")]
    public async Task FormReplay_mode_selection_does_not_repeat_configuration(string action)
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var html = await Page(client, "/OperationModes");
        var form = Assert.Single(html.Split("<form").Skip(1), fragment => fragment.Contains($"formaction=\"{action}\""));
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(form),
            ["ConfirmOnlinePrerequisites"] = "true",
            ["ReuseExistingDevice"] = "true",
            ["ExistingDeviceId"] = "1"
        };
        _devicePosts.Clear();
        using var first = await client.PostAsync(action, new FormUrlEncodedContent(fields), _token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Single(_devicePosts, call => call == "/set_configuration.fcgi");
        _devicePosts.Clear();
        using var duplicate = await client.PostAsync(action, new FormUrlEncodedContent(fields), _token);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Empty(_devicePosts);
    }

    [Fact]
    public async Task FormReplay_concurrent_online_setup_after_lost_creation_never_configures_or_recreates()
    {
        const string create = "/create_objects.fcgi";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub(), loseResponseAt: create, delayAt: create, delayValidation: () =>
        {
            entered.TrySetResult();
            return release.Task;
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var form = PostForm(await Page(client, "/DocumentedFeatures"), "/DocumentedFeatures/OnlineMode");
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(form),
            ["OnlineUseExistingDevice"] = "false",
            ["OnlineServerName"] = "SyntheticServer",
            ["OnlineServerUrl"] = "http://127.0.0.1:6601"
        };
        _devicePosts.Clear();
        Task<HttpResponseMessage> Submit() => client.PostAsync(FormAction(form), new FormUrlEncodedContent(fields), _token);
        var first = Submit();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), _token);
        var second = Submit();
        var third = Submit();
        try
        {
            var overflow = await Task.WhenAny(second, third).WaitAsync(TimeSpan.FromSeconds(5), _token);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await overflow).StatusCode);
        }
        finally
        {
            release.TrySetResult();
        }
        using var initial = await first;
        using var a = await second;
        using var b = await third;
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        Assert.Single(new[] { a, b }, response => response.StatusCode == HttpStatusCode.Conflict);
        Assert.Single(_devicePosts, call => call == create);
        Assert.DoesNotContain("/set_configuration.fcgi", _devicePosts);
    }

    [Fact]
    public void FormReplay_requires_validated_reference_and_bounds_history_per_action()
    {
        var session = new TestSession();
        var provider = new DeviceFormContext();
        var filter = new SingleSubmissionAttribute();
        var action = new ActionDescriptor();
        IActionResult? Submit(ActionDescriptor target, string? data)
        {
            var http = new DefaultHttpContext { Session = session };
            if (data != null)
                Assert.True(provider.ValidateAdditionalData(http, data));
            var request = new ActionContext(http, new RouteData(), target);
            var executing = new ActionExecutingContext(request, [], new Dictionary<string, object?>(), new object());
            filter.OnActionExecuting(executing);
            return executing.Result;
        }

        Assert.IsType<BadRequestResult>(Submit(action, null));
        var first = provider.GetAdditionalData(new DefaultHttpContext { Session = session });
        var other = new ActionDescriptor();
        var anotherTab = provider.GetAdditionalData(new DefaultHttpContext { Session = session });
        Assert.Null(Submit(action, first));
        Assert.Null(Submit(other, first));
        var sixteenth = provider.GetAdditionalData(new DefaultHttpContext { Session = session });
        for (var i = 1; i < 15; i++)
            Assert.Null(Submit(action, provider.GetAdditionalData(new DefaultHttpContext { Session = session })));
        Assert.Null(Submit(action, sixteenth));
        Assert.IsType<ConflictObjectResult>(Submit(action, anotherTab));
        Assert.IsType<ConflictObjectResult>(Submit(action, first));
        Assert.Null(Submit(action, provider.GetAdditionalData(new DefaultHttpContext { Session = session })));
        Assert.IsType<ConflictObjectResult>(Submit(action, first));
        Assert.IsType<ConflictObjectResult>(Submit(action, anotherTab));
        Assert.Null(Submit(other, anotherTab));
        Assert.IsType<ConflictObjectResult>(Submit(other, first));
        for (var i = 0; i < 48; i++)
            Assert.Null(Submit(action, provider.GetAdditionalData(new DefaultHttpContext { Session = session })));
        Assert.IsType<ConflictObjectResult>(Submit(action, first));
        Assert.True(session.Keys.Count() <= 5);
    }

    [Fact]
    public async Task FormReplay_rollover_rejects_old_tabs_and_accepts_new_form_without_duplicate_creation()
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        const string path = "/Groups/Create";
        async Task<string> Open() => AntiforgeryToken(PostForm(await Page(client, path), path));
        async Task<HttpStatusCode> Send(string token, int index)
        {
            using var response = await client.PostAsync(path, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Name"] = $"SyntheticGroup{index}",
                ["__RequestVerificationToken"] = token
            }), _token);
            return response.StatusCode;
        }
        var first = await Open();
        var pending = await Open();
        var last = await Open();
        _devicePosts.Clear();
        Assert.Equal(HttpStatusCode.Redirect, await Send(first, 1));
        for (var i = 2; i <= 15; i++)
            Assert.Equal(HttpStatusCode.Redirect, await Send(await Open(), i));
        Assert.Equal(HttpStatusCode.Redirect, await Send(last, 16));
        Assert.Equal(HttpStatusCode.Conflict, await Send(pending, 17));
        Assert.Equal(HttpStatusCode.Redirect, await Send(await Open(), 17));
        Assert.Equal(HttpStatusCode.Conflict, await Send(first, 1));
        Assert.Equal(17, _devicePosts.Count(call => call == "/create_objects.fcgi"));
    }

    [Theory]
    [InlineData(":legacy")]
    [InlineData(":invalid:00000000000000000000000000000000")]
    [InlineData(":00000000:missing")]
    public void FormReplay_invalid_metadata_does_not_authorize_submission(string data)
    {
        var context = new DefaultHttpContext { Session = new TestSession() };
        Assert.False(new DeviceFormContext().ValidateAdditionalData(context, data));
        Assert.Empty(context.Items);
    }

    [Fact]
    public void FormReplay_session_loss_rejects_previous_device_form_even_after_reconnection()
    {
        var session = new TestSession();
        var provider = new DeviceFormContext();
        var http = new DefaultHttpContext { Session = session };
        DeviceFormContext.Renew(session);
        var old = provider.GetAdditionalData(http);
        session.Clear();
        Assert.False(provider.ValidateAdditionalData(http, old));
        DeviceFormContext.EnsureInitialized(session);
        Assert.False(provider.ValidateAdditionalData(http, old));
        Assert.True(provider.ValidateAdditionalData(http, provider.GetAdditionalData(http)));
    }

    [Theory]
    [InlineData("/Catra", "/Catra/Open", false)]
    [InlineData("/Catra", "/Catra/Open", true)]
    [InlineData("/Hardware/RelayAction", "/Hardware/RelayAction", false)]
    [InlineData("/RemoteActions", "/RemoteActions/Execute", true)]
    [InlineData("/Groups/Create", "/Groups/Create", false)]
    [InlineData("/Groups/Create", "/Groups/Create", true)]
    public async Task FormReplay_blocks_duplicate_even_after_lost_response_but_allows_new_decision(
        string page, string path, bool lost)
    {
        var endpoint = path == "/Groups/Create" ? "/create_objects.fcgi" : "/execute_actions.fcgi";
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub(), loseResponseAt: lost ? endpoint : null);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var form = PostForm(await Page(client, page), path);
        Dictionary<string, string> fields = path switch
        {
            "/Catra/Open" => new() { ["ActionType"] = "allow", ["AllowDirection"] = "clockwise" },
            "/RemoteActions/Execute" => new() { ["Action"] = "open_door", ["Door"] = "1" },
            "/Hardware/RelayAction" => new() { ["DoorNumber"] = "1" },
            _ => new() { ["Name"] = "SyntheticGroup" }
        };
        fields["__RequestVerificationToken"] = AntiforgeryToken(form);
        Task<HttpResponseMessage> Submit() => client.PostAsync(FormAction(form), new FormUrlEncodedContent(fields), _token);
        using var first = await Submit();
        var redisplay = path == "/Groups/Create" && lost;
        Assert.Equal(redisplay ? HttpStatusCode.OK : HttpStatusCode.Redirect, first.StatusCode);
        Assert.Single(_devicePosts, call => call == endpoint);
        using var duplicate = await Submit();
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.True(duplicate.Headers.CacheControl?.NoStore);
        Assert.Contains("Confira", await duplicate.Content.ReadAsStringAsync(_token));
        Assert.Single(_devicePosts, call => call == endpoint);
        if (redisplay)
        {
            var html = await first.Content.ReadAsStringAsync(_token);
            Assert.Contains("Confira a lista de grupos", WebUtility.HtmlDecode(html));
            fields["__RequestVerificationToken"] = AntiforgeryToken(PostForm(html, path));
            using var retry = await Submit();
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        }
        else
        {
            await Post(client, page, path, fields);
        }
        Assert.Equal(2, _devicePosts.Count(call => call == endpoint));
    }
}
