extern alias ControlIdDeviceStub;

using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Security;
using Microsoft.AspNetCore.Http;
using Responder = ControlIdDeviceStub::StubScenarioResponder;
using Runtime = ControlIdDeviceStub::StubRuntimeState;
using Scenario = ControlIdDeviceStub::StubScenario;

namespace Integracao.ControlID.PoC.Tests.Tools;

public sealed class ScenarioAndInputTests
{
    private readonly ControlIdInputSanitizer _sanitizer = new();

    [Fact]
    public async Task Advertised_faults_intercept_only_the_configured_endpoint()
    {
        var runtime = new Runtime();
        foreach (var name in Scenario.Names)
        {
            runtime.ConfigureScenario(name, delayMs: 0, endpoint: "Load_Objects.fcgi");
            var context = new DefaultHttpContext();
            context.Request.QueryString = new QueryString("?session=synthetic");

            Assert.Null(await Responder.TryCreateAsync(context, runtime, "/load_objects.fcgi.extra"));
            Assert.Empty(context.Response.Headers);

            var result = await Responder.TryCreateAsync(context, runtime, "/LOAD_OBJECTS.fcgi");
            if (name == "session-response-drop")
            {
                // A perda da resposta de sessão não deve interromper consultas de objetos.
                Assert.Null(result);
                var arrival = runtime.BeginRequest("/load_objects.fcgi", context.Request.Query);
                var response = ControlIdDeviceStub::StubEndpointRouter.Route(context.Request, "/load_objects.fcgi",
                    System.Text.Json.Nodes.JsonNode.Parse("""{"object":"users"}"""), arrival);
                Assert.IsNotType<ControlIdDeviceStub::StubNetworkDropResult>(response);
                Assert.False(arrival.Device.ProbeSessionActive);
            }
            else if (name is "normal" or "slow")
                Assert.Null(result);
            else
                Assert.True(result is not null, $"Scenario '{name}' did not intercept the matching request.");
        }
    }

    [Fact]
    public void Session_activity_tracks_token_and_expiration_independently_of_device_metadata()
    {
        var session = new SessionInfo
        {
            DeviceAddress = "https://device.example.test",
            CreatedAt = DateTime.UnixEpoch,
            DeviceName = "Simulator",
            DeviceSerial = "TEST-001",
            Username = "fixture"
        };

        Assert.False(session.IsActive);
        session.SessionString = "synthetic";
        Assert.True(session.IsActive);
        session.ExpiresAt = DateTime.UnixEpoch;
        Assert.False(session.IsActive);
        session.ExpiresAt = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        Assert.True(session.IsActive);
        session.SessionString = " \t ";
        Assert.False(session.IsActive);
    }

    [Theory]
    [InlineData("reader.lab.test", true)]
    [InlineData("reader.zone.lab.test", true)]
    [InlineData("lab.test", false)]
    [InlineData("otherlab.test", false)]
    [InlineData("reader.lab.test.other.test", false)]
    public void Wildcard_requires_a_subdomain_at_a_label_boundary(string host, bool allowed)
    {
        var sanitizer = new ControlIdInputSanitizer(Microsoft.Extensions.Options.Options.Create(new ControlIdEgressOptions
        {
            RequireAllowedDeviceHosts = true,
            AllowedDeviceHosts = ["*", " *.LAB.TEST "]
        }));

        var success = sanitizer.TryNormalizeBaseAddress(host, "https", 8443, out var address, out var error);

        Assert.Equal(allowed, success);
        Assert.Equal(allowed ? $"https://{host}:8443" : string.Empty, address);
        Assert.Equal(allowed, string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Overlong_address_is_rejected_before_uri_parsing()
    {
        var success = _sanitizer.TryNormalizeBaseAddress(new string('x', 2049), "https", null, out var address, out var error);

        Assert.False(success);
        Assert.Empty(address);
        Assert.Contains("caracteres", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Blank_json_body_becomes_an_empty_object()
    {
        using var content = _sanitizer.BuildSanitizedContent(new() { BodyKind = "json" }, " \t ");

        Assert.NotNull(content);
        Assert.Equal("application/json", content.Headers.ContentType?.MediaType);
        Assert.Equal("{}", await content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"fields":null,"files":null}""")]
    public void Missing_multipart_collections_do_not_create_phantom_parts(string body)
    {
        using var content = _sanitizer.BuildSanitizedContent(new() { BodyKind = "multipart" }, body);

        Assert.Empty(Assert.IsType<MultipartFormDataContent>(content));
    }

    [Fact]
    public async Task Multipart_null_values_use_safe_defaults_without_losing_file_bytes()
    {
        const string body = """
            {"fields":{"label":null},"files":[
              {"name":"sample","fileName":null,"contentType":null,"base64Content":"AAEC"}
            ]}
            """;
        using var content = _sanitizer.BuildSanitizedContent(new() { BodyKind = "multipart" }, body);
        var parts = Assert.IsType<MultipartFormDataContent>(content).ToArray();
        var cancellation = TestContext.Current.CancellationToken;

        Assert.Collection(parts,
            field => Assert.Equal("label", field.Headers.ContentDisposition?.Name?.Trim('"')),
            file =>
            {
                Assert.Equal("payload.bin", file.Headers.ContentDisposition?.FileName?.Trim('"'));
                Assert.Equal("application/octet-stream", file.Headers.ContentType?.MediaType);
            });
        Assert.Empty(await parts[0].ReadAsStringAsync(cancellation));
        Assert.Equal(new byte[] { 0, 1, 2 }, await parts[1].ReadAsByteArrayAsync(cancellation));
    }

    [Fact]
    public void Multipart_rejects_a_null_file_part_name()
    {
        const string body = """{"files":[{"name":null,"base64Content":"AAEC"}]}""";

        Assert.Throws<InvalidOperationException>(() => _sanitizer.BuildSanitizedContent(new() { BodyKind = "multipart" }, body));
    }

    [Fact]
    public void Valid_base64_exceeding_the_decoded_limit_is_rejected_for_size()
    {
        // Each complete quartet decodes to three bytes. Avoid allocating a second source buffer.
        const int limit = 25 * 1024 * 1024;
        var body = new string('A', (limit / 3 + 1) * 4);

        var error = Assert.Throws<InvalidOperationException>(() =>
            _sanitizer.BuildSanitizedContent(new() { BodyKind = "binary" }, body));

        Assert.Contains("limite", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
