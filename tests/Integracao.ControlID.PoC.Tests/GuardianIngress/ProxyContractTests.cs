extern alias SigningProxy;

using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using ProxyOptions = SigningProxy::SigningProxyOptions;
using ProxyResponse = SigningProxy::ProxyResponseResult;

namespace Integracao.ControlID.PoC.Tests.GuardianIngress;

public class ProxyContractTests
{
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Explicit_blank_prefix_rejects_the_whole_configuration(string prefix)
    {
        var options = Options(new()
        {
            ["Proxy:SharedKey"] = Guid.NewGuid().ToString(),
            ["Proxy:AllowedPathPrefixes:0"] = "/notify",
            ["Proxy:AllowedPathPrefixes:1"] = prefix
        });
        var error = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("AllowedPathPrefixes", error.Message);
    }

    private static ProxyOptions Options(Dictionary<string, string?> values) =>
        ProxyOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    [Theory]
    [InlineData("ftp://example.invalid")]
    [InlineData("https://example.invalid/?q=1")]
    [InlineData("http://user@example.invalid")]
    public void Invalid_forwarding_destination_is_rejected(string address)
    {
        var options = Options(new() { ["Proxy:ForwardBaseUrl"] = address, ["Proxy:SharedKey"] = Guid.NewGuid().ToString() });
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void Empty_prefix_configuration_preserves_only_the_default_routes()
    {
        var options = Options(new()
        {
            ["Proxy:SharedKey"] = Guid.NewGuid().ToString(),
            ["Proxy:AllowedPathPrefixes"] = "",
            ["Proxy:NonceHeaderName"] = "X-Test-Nonce",
            ["Proxy:SignatureHeaderName"] = "X-Test-Signature",
            ["Proxy:SharedKeyHeaderName"] = "X-Test-Key",
            ["Proxy:TimestampHeaderName"] = "X-Test-Time",
            ["Proxy:InboundSharedKeyHeaderName"] = "X-Test-Source"
        });
        options.Validate();
        Assert.True(options.IsPathAllowed("/api/notifications/card"));
        Assert.False(options.IsPathAllowed("/"));
        Assert.False(options.IsPathAllowed("/other"));
        Assert.Equal("X-Test-Nonce", options.NonceHeaderName);
        Assert.Equal("X-Test-Signature", options.SignatureHeaderName);
        Assert.Equal("X-Test-Key", options.SharedKeyHeaderName);
        Assert.Equal("X-Test-Time", options.TimestampHeaderName);
        Assert.Equal("X-Test-Source", options.InboundSharedKeyHeaderName);
    }

    [Fact]
    public void Defaults_require_configuration_and_limit_clients_to_loopback()
    {
        var options = Options(new());
        Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.True(options.IsRemoteAddressAllowed(IPAddress.Loopback));
        Assert.False(options.IsRemoteAddressAllowed(null));
        Assert.False(options.IsRemoteAddressAllowed(IPAddress.Parse("192.0.2.1")));
        Assert.False(options.IsPathAllowed(default));
        var request = new DefaultHttpContext().Request;
        request.Path = default;
        Assert.True(options.HasInboundSharedKeyMatch(request));
        Assert.Equal(new Uri("http://localhost:5000/"), options.BuildTargetUri(request));
        request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.Path = null!;
        Assert.Null(request.Path.Value);
        Assert.Equal(new Uri("http://localhost:5000/"), options.BuildTargetUri(request));
    }

    [Fact]
    public void Configured_origin_path_key_and_size_limits_are_independent()
    {
        var key = Guid.NewGuid().ToString();
        var options = Options(new()
        {
            ["Proxy:ForwardBaseUrl"] = "https://example.invalid",
            ["Proxy:SharedKey"] = Guid.NewGuid().ToString(),
            ["Proxy:InboundSharedKey"] = key,
            ["Proxy:AllowedPathPrefixes:0"] = "/notify",
            ["Proxy:AllowLoopback"] = "false",
            ["Proxy:AllowedRemoteIps:0"] = "invalid",
            ["Proxy:AllowedRemoteIps:1"] = "192.0.2.1",
            ["Proxy:MaxBodyBytes"] = "1",
            ["Proxy:MaxResponseBytes"] = "999999999"
        });
        options.Validate();
        Assert.Equal(1024, options.MaxBodyBytes);
        Assert.Equal(25 * 1024 * 1024, options.MaxResponseBytes);
        Assert.False(options.IsRemoteAddressAllowed(IPAddress.Loopback));
        Assert.True(options.IsRemoteAddressAllowed(IPAddress.Parse("192.0.2.1")));
        Assert.True(options.IsPathAllowed("/NOTIFY"));
        Assert.False(options.IsPathAllowed("/notifyOther"));
        var request = new DefaultHttpContext().Request;
        request.Path = "/notify/event";
        request.QueryString = new QueryString("?page=1");
        Assert.True(options.IsPathAllowed(request.Path));
        Assert.Equal(new Uri("https://example.invalid/notify/event?page=1"), options.BuildTargetUri(request));
        Assert.False(options.HasInboundSharedKeyMatch(request));
        request.Headers[options.InboundSharedKeyHeaderName] = "short";
        Assert.False(options.HasInboundSharedKeyMatch(request));
        request.Headers[options.InboundSharedKeyHeaderName] = Guid.NewGuid().ToString();
        Assert.False(options.HasInboundSharedKeyMatch(request));
        request.Headers[options.InboundSharedKeyHeaderName] = key;
        Assert.True(options.HasInboundSharedKeyMatch(request));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("application/octet-stream")]
    public async Task Response_preserves_bytes_status_and_optional_media_type(string? mediaType)
    {
        var context = new DefaultHttpContext();
        using var stream = new MemoryStream();
        context.Response.Body = stream;
        byte[] body = [0, 127, 255];
        await new ProxyResponse(202, mediaType, body).ExecuteAsync(context);
        Assert.Equal(202, context.Response.StatusCode);
        Assert.Equal(mediaType, context.Response.ContentType);
        Assert.Equal(body, stream.ToArray());
    }
}
