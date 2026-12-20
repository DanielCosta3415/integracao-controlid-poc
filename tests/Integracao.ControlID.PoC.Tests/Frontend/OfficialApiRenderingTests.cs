using System.Net;
using System.Text.RegularExpressions;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Integracao.ControlID.PoC.Services.Push;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class OfficialApiRenderingTests : IDisposable
{
    private const string Invoke = "/OfficialApi/Invoke";
    private const string Address = "http://127.0.0.1:6600";
    private readonly CancellationToken _token = TestContext.Current.CancellationToken;
    private readonly PocWebApplicationFactory _factory = new();
    private readonly DeviceHandler _device = new();
    private readonly HttpClient _client;
    private readonly IServiceProvider _services;

    public OfficialApiRenderingTests()
    {
        var app = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddHttpClient(OfficialApiInvokerService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _device)));
        _client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        _services = app.Services;
    }

    [Fact]
    public async Task Catalog_FiltersCallbacks_AndExplainsEmptyIntersection()
    {
        await SignInAsync();
        const string filters = "/OfficialApi?category=Callbacks%20Online&method=POST&direction=server-callback";
        var callbacks = await PageAsync(filters + "&session=optional");
        Assert.Contains("data-endpoint-id=\"cb-new-user-identified\"", callbacks);
        Assert.DoesNotContain("data-endpoint-id=\"load-objects\"", callbacks);
        Assert.Contains("value=\"optional\" selected", callbacks);

        var empty = await PageAsync("/OfficialApi?category=Objetos&direction=server-callback&session=required");
        Assert.Contains("0 endpoints filtrados", empty);
        Assert.Contains("Nenhum endpoint corresponde aos filtros informados", empty);
        Assert.Contains("Limpar filtro", empty);
        Assert.DoesNotContain("data-endpoint-id=", empty);
        Assert.Empty(_device.Paths);
    }

    [Fact]
    public async Task Callback_ShowsContractWithoutForm_AndRejectsManualSubmission()
    {
        await SignInAsync();
        const string id = "cb-new-user-identified";
        var page = await PageAsync($"{Invoke}/{id}");
        Assert.Contains("Servidor recebe callback", page);
        Assert.Contains("/new_user_identified.fcgi", page);
        Assert.Contains("Contrato visual", page);
        Assert.DoesNotContain("Invocar endpoint", page);
        Assert.DoesNotContain("name=\"RequestBody\"", page);

        var form = await PageAsync($"{Invoke}/system-information");
        var rejected = await SubmitAsync(form, id);
        Assert.Contains("Este endpoint é um callback", WebUtility.HtmlDecode(rejected));
        Assert.DoesNotContain("data-invocation-success", rejected);
        Assert.Empty(_device.Paths);
    }

    [Fact]
    public async Task ProtectedEndpoint_RemovesInjectedSession_AndKeepsDraftWhenSessionIsMissing()
    {
        await SignInAsync();
        const string id = "export-objects";
        const string draft = """{"object":"groups"}""";
        var form = await PageAsync($"{Invoke}/{id}");
        Assert.Contains("O retorno pode ser um arquivo binário", WebUtility.HtmlDecode(form));
        Assert.Contains("role=\"status\"", form);
        Assert.Contains("sessão ativa mantida no servidor", WebUtility.HtmlDecode(form));
        Assert.DoesNotContain("name=\"SessionString\"", form);
        Assert.Contains("for=\"DeviceAddress\"", form);
        Assert.Contains("id=\"DeviceAddress\"", form);
        Assert.Contains("for=\"RequestBody\"", form);
        Assert.Contains("id=\"RequestBody\"", form);
        Assert.DoesNotContain("official-endpoint-response", form);

        var rejected = await SubmitAsync(form, id, draft, "?limit=1&SeSsIoN=fixture-marker");
        Assert.Contains("A sessao oficial e gerenciada pelo servidor.", rejected);
        Assert.DoesNotContain("fixture-marker", rejected);
        Assert.DoesNotContain("data-invocation-success", rejected);
        Assert.Contains(draft, WebUtility.HtmlDecode(rejected));

        var missing = await SubmitAsync(rejected, id, draft);
        Assert.Contains("Esta operacao exige uma sessao ativa.", missing);
        Assert.Contains("data-invocation-success=\"false\"", missing);
        Assert.Contains(draft, WebUtility.HtmlDecode(missing));
        Assert.Empty(_device.Paths);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "application/json", "true", "texto", "Sucesso")]
    [InlineData(HttpStatusCode.BadRequest, "text/plain", "false", "texto", "Erro")]
    [InlineData(HttpStatusCode.OK, "application/octet-stream", "true", "binário", "Sucesso")]
    [InlineData(HttpStatusCode.OK, "application/octet-stream", "true", "binário", "Sucesso", 1)]
    public async Task Invocation_RendersStatusFormatAndAccessibleResponsePanel(
        HttpStatusCode status, string mediaType, string success, string format, string badge, int length = 4)
    {
        await SignInAsync();
        const string id = "system-information";
        var form = await PageAsync($"{Invoke}/{id}");
        Assert.Contains("Invocar endpoint", form);
        Assert.DoesNotContain("sessão ativa mantida no servidor", WebUtility.HtmlDecode(form));
        Assert.Contains("name=\"EndpointId\"", form);
        Assert.Contains($"value=\"{id}\"", form);
        _device.Status = status;
        _device.MediaType = mediaType;
        _device.Length = length;

        var result = await SubmitAsync(form, id);
        Assert.Equal("/system_information.fcgi", Assert.Single(_device.Paths));
        Assert.Contains($"data-invocation-success=\"{success}\"", result);
        Assert.Contains($"<strong>{(int)status}</strong>", result);
        Assert.Contains($"<strong>{mediaType}</strong>", result);
        Assert.Contains($"<strong>{format}</strong>", WebUtility.HtmlDecode(result));
        Assert.Contains($">{badge}</span>", result);
        Assert.Contains("<details class=\"raw-panel\" open", result);
        Assert.Contains("aria-controls=\"official-endpoint-response\"", result);
        Assert.Contains("id=\"official-endpoint-response-summary\"", result);
        Assert.Contains("<pre id=\"official-endpoint-response\"", result);
        Assert.Contains("aria-labelledby=\"official-endpoint-response-summary\"", result);
        if (format == "texto")
        {
            Assert.Contains("&lt;fixture&gt;", result);
            Assert.DoesNotContain("<fixture>", result);
        }
        else
        {
            Assert.Contains(length == 1 ? ">Tamanho: 1 byte</pre>" : ">Tamanho: 4 bytes</pre>", result);
            Assert.DoesNotContain(length == 1 ? "AA==" : "AAEC/w==", result);
        }
    }

    [Fact]
    public async Task FirstCatalogLogin_after_local_sign_in_sends_only_once_in_parallel()
    {
        await SignInAsync();
        _device.Status = HttpStatusCode.OK;
        var form = await PageAsync($"{Invoke}/login");
        await PageAsync($"{Invoke}/system-information");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _device.BeforeResponse = ct =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        Task<HttpResponseMessage> Send() => PostAsync(Invoke, form, new()
        {
            ["EndpointId"] = "login",
            ["DeviceAddress"] = Address,
            ["RequestBody"] = "{}"
        });
        var first = Send();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), _token);
        var second = Send();
        var third = Send();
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
        Assert.Equal("/login.fcgi", Assert.Single(_device.Paths));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("fixture-user")]
    public async Task PushQueue_same_form_cannot_enqueue_twice_without_device_login(string? user)
    {
        await SignInAsync();
        const string path = "/PushCenter/Queue";
        var form = await PageAsync("/PushCenter");
        var fields = new Dictionary<string, string>
        {
            ["QueueCommand.DeviceId"] = "synthetic",
            ["QueueCommand.CommandType"] = "custom",
            ["QueueCommand.Payload"] = """{"actions":[]}"""
        };
        if (user != null)
            fields["QueueCommand.UserId"] = user;
        Task<HttpResponseMessage> Send(string html) => PostAsync(path, html, new(fields));
        using var first = await Send(form);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        using var repeat = await Send(form);
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
        Assert.True(repeat.Headers.CacheControl?.NoStore);
        using var next = await Send(await PageAsync("/PushCenter"));
        Assert.Equal(HttpStatusCode.Redirect, next.StatusCode);
        using var scope = _services.CreateScope();
        var workflow = scope.ServiceProvider.GetRequiredService<PushCommandWorkflowService>();
        Assert.Equal(2, await workflow.CountAsync());
        var commands = await workflow.GetRecentAsync();
        Assert.All(commands, command => Assert.Equal(PushCommandStatuses.Queued, command.Status));
        Assert.All(commands, command => Assert.Equal(user ?? string.Empty, command.UserId));
        Assert.NotEqual(commands[0].CommandId, commands[1].CommandId);
        Assert.Empty(_device.Paths);
    }

    private async Task SignInAsync()
    {
        var password = Guid.NewGuid().ToString("N");
        var login = new Dictionary<string, string> { ["Username"] = "fixture", ["Password"] = password };
        using var registration = await PostAsync("/Auth/Register", await PageAsync("/Auth/Register"), new(login)
        {
            ["Name"] = "Synthetic Operator",
            ["Email"] = "fixture@example.invalid",
            ["Phone"] = "5511000000000",
            ["ConfirmPassword"] = password
        });
        Assert.Equal(HttpStatusCode.Redirect, registration.StatusCode);
        using var session = await PostAsync("/Auth/LocalLogin", await PageAsync("/Auth/LocalLogin"), login);
        Assert.Equal(HttpStatusCode.Redirect, session.StatusCode);
    }

    private async Task<string> PageAsync(string path)
    {
        using var response = await _client.GetAsync(path, _token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(_token);
    }

    private async Task<string> SubmitAsync(string form, string id, string body = "", string query = "")
    {
        using var response = await PostAsync(Invoke, form, new()
        {
            ["EndpointId"] = id,
            ["DeviceAddress"] = Address,
            ["RequestBody"] = body,
            ["AdditionalQuery"] = query
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(_token);
    }

    private async Task<HttpResponseMessage> PostAsync(string path, string form, Dictionary<string, string> fields)
    {
        var match = Regex.Match(form, """name="__RequestVerificationToken"[^>]*value="([^"]+)""");
        Assert.True(match.Success);
        fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(match.Groups[1].Value);
        using var content = new FormUrlEncodedContent(fields);
        return await _client.PostAsync(path, content, _token);
    }

    private sealed class DeviceHandler : HttpMessageHandler
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Paths { get; } = new();
        public HttpStatusCode Status { get; set; }
        public string MediaType { get; set; } = "application/json";
        public int Length { get; set; } = 4;

        public Func<CancellationToken, Task>? BeforeResponse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Enqueue(request.RequestUri!.AbsolutePath);
            if (BeforeResponse != null)
                await BeforeResponse(cancellationToken);
            Assert.Equal(HttpMethod.Post, request.Method);
            var content = MediaType == "application/octet-stream"
                ? new ByteArrayContent([0, 1, 2, 255], 0, Length)
                : new StringContent("""{"model":"<fixture>"}""");
            content.Headers.ContentType = new(MediaType);
            return new HttpResponseMessage(Status) { Content = content };
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _device.Dispose();
    }
}
