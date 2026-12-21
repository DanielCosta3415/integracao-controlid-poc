extern alias ControlIdDeviceStub;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Runtime = ControlIdDeviceStub::StubRuntimeState;

namespace Integracao.ControlID.PoC.Tests.Tools;

public sealed class StubPipelineTests
{
    private sealed class PausedEmptyBody : MemoryStream
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            await Resume.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return 0;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task In_flight_logout_cannot_close_a_replacement_session(bool reset)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = timeout.Token;
        using var factory = new WebApplicationFactory<Runtime>();
        using var app = factory.WithWebHostBuilder(builder => builder
            .UseSetting("Stub:StrictContract", "true").UseSetting("Stub:SessionLifetimeSeconds", "0"));
        using var client = app.CreateClient();
        async Task<string> Login()
        {
            using var response = await client.PostAsJsonAsync("/login.fcgi",
                new { login = "fixture", password = Guid.NewGuid().ToString("N") }, ct);
            return (await ReadAsync(response)).GetProperty("session").GetString()!;
        }

        var original = await Login();
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var body = new PausedEmptyBody();
        // Pause after BeginRequest captured the device, before routing the logout.
        var logout = app.Server.SendAsync(context =>
        {
            context.Request.Method = "POST";
            context.Request.Path = "/logout.fcgi";
            context.Request.QueryString = Microsoft.AspNetCore.Http.QueryString.Create("session", original);
            context.Request.ContentLength = null;
            context.Request.Body = body;
        }, ct);
        string replacement;
        try
        {
            await body.Reading.Task.WaitAsync(ct);
            using var observed = await client.GetAsync("/__stub/status", ct);
            var pending = await ReadAsync(observed);
            Assert.True(pending.GetProperty("probe_session_active").GetBoolean());
            Assert.Equal(0, pending.GetProperty("requests").GetProperty("/logout.fcgi").GetProperty("count").GetInt32());
            if (reset)
            {
                using var response = await client.PostAsJsonAsync("/__stub/reset", new { datasetSize = 1 }, ct);
                Assert.False((await ReadAsync(response)).GetProperty("probe_session_active").GetBoolean());
            }
            replacement = await Login();
        }
        finally
        {
            body.Resume.TrySetResult();
        }
        var completed = await logout;
        using var responseBody = completed.Response.Body;
        Assert.Equal(200, completed.Response.StatusCode);
        using var status = await client.GetAsync("/__stub/status", ct);
        var snapshot = await ReadAsync(status);
        Assert.True(snapshot.GetProperty("probe_session_active").GetBoolean());
        Assert.Equal(0, snapshot.GetProperty("probe_query_mismatches").GetInt32());
        var requests = snapshot.GetProperty("requests");
        Assert.Equal(reset ? 1 : 2, requests.GetProperty("/login.fcgi").GetProperty("count").GetInt32());
        Assert.Equal(!reset, requests.TryGetProperty("/logout.fcgi", out _));
        foreach (var (session, valid) in new[] { (original, false), (replacement, true) })
        {
            using var response = await client.PostAsync("/session_is_valid.fcgi?session=" + Uri.EscapeDataString(session), null, ct);
            Assert.Equal(valid, (await ReadAsync(response)).GetProperty("session_is_valid").GetBoolean());
        }
    }

    private sealed class SessionClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }

    [Fact]
    public void Lost_login_response_expires_without_client_cleanup_and_does_not_expire_a_replacement()
    {
        var clock = new SessionClock();
        var runtime = new Runtime(true, 10, clock);
        const string login = "/login.fcgi";
        runtime.ConfigureScenario("session-response-drop", endpoint: login);
        void DropResponse()
        {
            var request = new Microsoft.AspNetCore.Http.DefaultHttpContext().Request;
            Assert.IsType<ControlIdDeviceStub::StubNetworkDropResult>(
                ControlIdDeviceStub::StubEndpointRouter.Route(request, login, null, runtime.BeginRequest(login)));
        }
        bool Active() => JsonSerializer.SerializeToElement(runtime.CreateStatus()).GetProperty("probe_session_active").GetBoolean();

        DropResponse();
        Assert.True(Active());
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(Active());
        DropResponse();
        clock.Advance(TimeSpan.FromSeconds(9));
        DropResponse();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(Active());
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.False(Active());
    }

    [Fact]
    public void Strict_session_matches_model_after_every_four_step_trace_prefix()
    {
        const string actions = "LORTS"; // Login, logout, reset, tick, stale logout.
        var traces = from a in actions
                     from b in actions
                     from c in actions
                     from d in actions
                     select new[] { a, b, c, d };
        foreach (var steps in traces)
        {
            var clock = new SessionClock();
            var runtime = new Runtime(true, 2, clock);
            var issued = new List<string>();
            int? active = null;
            var remaining = 0;
            var trace = "";

            JsonElement Post(string path, string? token = null)
            {
                var request = new Microsoft.AspNetCore.Http.DefaultHttpContext().Request;
                request.Method = "POST";
                if (token != null)
                    request.QueryString = Microsoft.AspNetCore.Http.QueryString.Create("session", token);
                var result = ControlIdDeviceStub::StubEndpointRouter.Route(request, path, null,
                    runtime.BeginRequest(path, request.Query));
                return JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IValueHttpResult>(result).Value);
            }

            foreach (var action in steps)
            {
                trace += action;
                switch (action)
                {
                    case 'L':
                        var token = Post("/login.fcgi").GetProperty("session").GetString();
                        Assert.False(string.IsNullOrEmpty(token), trace);
                        Assert.DoesNotContain(token, issued);
                        active = issued.Count;
                        issued.Add(token);
                        remaining = 2;
                        break;
                    case 'O':
                        Post("/logout.fcgi", issued.LastOrDefault() ?? "unknown");
                        active = null;
                        break;
                    case 'R':
                        runtime.Reset(1, null);
                        active = null;
                        break;
                    case 'T':
                        clock.Advance(TimeSpan.FromSeconds(1));
                        if (--remaining == 0)
                            active = null;
                        break;
                    case 'S':
                        Post("/logout.fcgi", issued.Count >= 2 ? issued[^2] : "unknown");
                        break;
                }

                Assert.True(runtime.Device.ProbeSessionActive == active.HasValue, trace);
                for (var i = 0; i < issued.Count; i++)
                {
                    var valid = Post("/session_is_valid.fcgi", issued[i]).GetProperty("session_is_valid").GetBoolean();
                    Assert.True(valid == (i == active), $"Trace: {trace}, session index: {i}");
                }
            }
        }
    }

    [Fact]
    public void Negative_session_lifetime_is_not_silently_disabled()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Runtime(true, -1));
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(true, 10)]
    [InlineData(true, 0)]
    [InlineData(false, 10)]
    public async Task Session_lifetime_is_absolute_and_preserved_across_reset(bool strict, int seconds)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new SessionClock();
        using var factory = new WebApplicationFactory<Runtime>();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Stub:StrictContract", strict.ToString());
            builder.UseSetting("Stub:SessionLifetimeSeconds", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(clock));
        });
        using var client = app.CreateClient();
        async Task<string> Login()
        {
            using var login = await client.PostAsJsonAsync("/login.fcgi",
                new { login = "fixture", password = Guid.NewGuid().ToString("N") }, ct);
            return "?session=" + Uri.EscapeDataString((await ReadAsync(login)).GetProperty("session").GetString()!);
        }

        async Task Check(string query, bool active)
        {
            using var validity = await client.PostAsync("/session_is_valid.fcgi" + query, null, ct);
            Assert.Equal(active, (await ReadAsync(validity)).GetProperty("session_is_valid").GetBoolean());
            using var status = await client.GetAsync("/__stub/status", ct);
            Assert.Equal(active, (await ReadAsync(status)).GetProperty("probe_session_active").GetBoolean());
        }

        var expires = strict && seconds > 0;
        var window = TimeSpan.FromSeconds(seconds == 0 ? 10 : seconds);
        var first = await Login();
        clock.Advance(window - TimeSpan.FromTicks(1));
        await Check(first, true);
        clock.Advance(TimeSpan.FromTicks(1));
        await Check(first, !expires);
        var second = await Login();
        clock.Advance(window / 2);
        await Check(second, true);
        using var reset = await client.PostAsJsonAsync("/__stub/reset", new { datasetSize = 1 }, ct);
        Assert.False((await ReadAsync(reset)).GetProperty("probe_session_active").GetBoolean());
        var third = await Login();
        clock.Advance(window / 2);
        await Check(third, true);
        clock.Advance(window / 2 + TimeSpan.FromTicks(1));
        await Check(third, !expires);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Management_changes_only_the_selected_endpoint_and_reset_clears_counts(bool strict)
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new WebApplicationFactory<Runtime>();
        using var app = factory.WithWebHostBuilder(builder => builder.UseSetting("Stub:StrictContract", strict.ToString()));
        using var client = app.CreateClient();
        using var catalog = await client.GetAsync("/__stub/catalog", ct);
        var options = await ReadAsync(catalog);
        Assert.Contains(options.GetProperty("scenarios").EnumerateArray(), x => x.GetString() == "rate-limited");
        Assert.Contains(options.GetProperty("dataset_sizes").EnumerateArray(), x => x.GetInt32() == 100);

        const string path = "/load_objects.fcgi";
        using var configured = await client.PostAsJsonAsync("/__stub/scenario", new { name = "rate-limited", endpoint = path }, ct);
        var state = await ReadAsync(configured);
        Assert.Equal(strict ? "strict" : "permissive", state.GetProperty("contract_mode").GetString());
        Assert.Equal("synthetic", state.GetProperty("evidence").GetString());

        using var badName = await client.PostAsJsonAsync("/__stub/scenario", new { name = "unknown" }, ct);
        using var badSize = await client.PostAsJsonAsync("/__stub/reset", new { datasetSize = 3 }, ct);
        foreach (var bad in new[] { badName, badSize })
            Assert.False(string.IsNullOrWhiteSpace((await ReadAsync(bad, HttpStatusCode.BadRequest)).GetProperty("error").GetString()));

        var query = new { @object = "users", limit = 2 };
        using var limited = await client.PostAsJsonAsync(path, query, ct);
        Assert.Equal("simulated_rate_limit", (await ReadAsync(limited, HttpStatusCode.TooManyRequests)).GetProperty("error").GetString());
        Assert.Equal(TimeSpan.FromSeconds(2), limited.Headers.RetryAfter?.Delta);
        using var missing = await client.PostAsync("/session_is_valid.fcgi", null, ct);
        Assert.Equal(!strict, (await ReadAsync(missing)).GetProperty("session_is_valid").GetBoolean());
        using var login = await client.PostAsJsonAsync("/login.fcgi", new { login = "fixture", password = Guid.NewGuid().ToString("N") }, ct);
        var session = (await ReadAsync(login)).GetProperty("session").GetString();
        var validity = "/session_is_valid.fcgi?session=" + Uri.EscapeDataString(Assert.IsType<string>(session));
        using var unaffected = await client.PostAsync(validity, null, ct);
        Assert.True((await ReadAsync(unaffected)).GetProperty("session_is_valid").GetBoolean());
        using var status = await client.GetAsync("/__stub/status", ct);
        var counts = (await ReadAsync(status)).GetProperty("requests");
        Assert.Equal(1, counts.GetProperty(path).GetProperty("count").GetInt32());
        Assert.Equal(1, counts.GetProperty("/login.fcgi").GetProperty("count").GetInt32());
        Assert.Equal(2, counts.GetProperty("/session_is_valid.fcgi").GetProperty("count").GetInt32());
        Assert.Equal(3, counts.EnumerateObject().Count());

        using var reset = await client.PostAsJsonAsync("/__stub/reset", new { datasetSize = 100, profile = "idface" }, ct);
        var fresh = await ReadAsync(reset);
        Assert.Empty(fresh.GetProperty("requests").EnumerateObject());
        Assert.Equal("normal", fresh.GetProperty("scenario").GetProperty("name").GetString());
        Assert.Equal(100, fresh.GetProperty("dataset_size").GetInt32());
        Assert.False(fresh.GetProperty("probe_session_active").GetBoolean());
        using var stale = await client.PostAsync(validity, null, ct);
        Assert.Equal(!strict, (await ReadAsync(stale)).GetProperty("session_is_valid").GetBoolean());
        using var loaded = await client.PostAsJsonAsync(path, query, ct);
        Assert.Equal(2, (await ReadAsync(loaded)).GetProperty("users").GetArrayLength());
    }

    [Fact]
    public async Task Strict_contract_rejects_invalid_requests_before_scenario_and_records_all_attempts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new WebApplicationFactory<Runtime>();
        using var app = factory.WithWebHostBuilder(builder => builder.UseSetting("Stub:StrictContract", "true"));
        using var client = app.CreateClient();
        const string path = "/load_objects.fcgi";
        using var scenario = await client.PostAsJsonAsync("/__stub/scenario", new { name = "server-error" }, ct);
        scenario.EnsureSuccessStatusCode();
        using var unknown = await client.GetAsync("/missing.fcgi", ct);
        Assert.Equal("unknown_route", (await ReadAsync(unknown, HttpStatusCode.NotFound)).GetProperty("code").GetString());
        using var wrongMethod = await client.GetAsync(path, ct);
        Assert.Equal("invalid_method", (await ReadAsync(wrongMethod, HttpStatusCode.MethodNotAllowed)).GetProperty("code").GetString());
        Assert.Contains("POST", wrongMethod.Content.Headers.Allow);
        foreach (var body in new[] { "{", "[]", """{"object":"users","limit":0}""" })
        {
            using var payload = new StringContent(body, Encoding.UTF8, "application/json");
            using var invalid = await client.PostAsync(path, payload, ct);
            Assert.Equal("invalid_body", (await ReadAsync(invalid, HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        }
        using var before = await client.GetAsync("/__stub/status", ct);
        Assert.Equal(4, (await ReadAsync(before)).GetProperty("requests").GetProperty(path).GetProperty("count").GetInt32());
        using var valid = await client.PostAsJsonAsync(path, new { @object = "users" }, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, valid.StatusCode);
        using var status = await client.GetAsync("/__stub/status", ct);
        Assert.Equal(5, (await ReadAsync(status)).GetProperty("requests").GetProperty(path).GetProperty("count").GetInt32());
    }
}
