extern alias SigningProxy;

using System.Net;
using Integracao.ControlID.PoC.Services.Callbacks;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using ProxyOptions = SigningProxy::SigningProxyOptions;

namespace Integracao.ControlID.PoC.Tests.GuardianIngress;

public class ProxyPipelineTests
{
    private sealed class CanceledResponse : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new OperationCanceledException());
    }

    private sealed class ChunkedResponse(int size) : MemoryStream(new byte[size])
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 127)], cancellationToken);
    }

    [Fact]
    public async Task Proxy_filters_ingress_resigns_requests_and_bounds_responses()
    {
        var handler = new RecordingHttpMessageHandler();
        var key = Guid.NewGuid().ToString();
        var inbound = Guid.NewGuid().ToString();
        using var factory = new WebApplicationFactory<ProxyOptions>();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseContentRoot(Path.GetFullPath("../../../../../tools/ControlIdCallbackSigningProxy", AppContext.BaseDirectory));
            builder.UseSetting("Proxy:SharedKey", key);
            builder.UseSetting("Proxy:InboundSharedKey", inbound);
            builder.UseSetting("Proxy:ForwardBaseUrl", "https://example.invalid");
            builder.UseSetting("Proxy:AllowedPathPrefixes:0", "/notify");
            builder.UseSetting("Proxy:MaxBodyBytes", "1024");
            builder.UseSetting("Proxy:MaxResponseBytes", "1024");
            builder.UseSetting("Proxy:ForwardTimeoutSeconds", "1");
            builder.ConfigureServices(services =>
                services.AddHttpClient("forwarder").ConfigurePrimaryHttpMessageHandler(() => handler));
        });
        async Task<int> Send(string path = "/notify", bool local = true, bool authorized = true, int? size = null, bool knownLength = true, string query = "?page=1")
        {
            var result = await app.Server.SendAsync(context =>
            {
                context.Connection.RemoteIpAddress = local ? IPAddress.Loopback : null;
                var request = context.Request;
                request.Method = size.HasValue ? "POST" : "GET";
                request.Path = path;
                request.Headers.Authorization = "synthetic";
                request.Headers.Cookie = "synthetic";
                request.Headers["X-ControlID-Nonce"] = "replace";
                if (authorized)
                    request.Headers["X-ControlID-Proxy-Key"] = inbound;
                if (size.HasValue)
                {
                    request.QueryString = new QueryString(query);
                    request.Body = new MemoryStream(new byte[size.Value]);
                    request.ContentType = "application/octet-stream";
                    if (knownLength)
                        request.ContentLength = size;
                }
            }, TestContext.Current.CancellationToken);
            return result.Response.StatusCode;
        }

        Assert.Equal(404, await Send("/unknown"));
        Assert.Equal(403, await Send(local: false));
        Assert.Equal(401, await Send(authorized: false));
        Assert.Equal(413, await Send(size: 1025));
        Assert.Equal(413, await Send(size: 1025, knownLength: false));
        Assert.Empty(handler.Requests);
        handler.EnqueueJson("{}", HttpStatusCode.Accepted);
        Assert.Equal(202, await Send(size: 1024));
        var sent = Assert.Single(handler.Requests);
        Assert.Equal("https://example.invalid/notify?page=1", sent.Url);
        Assert.Equal("application/octet-stream", sent.ContentType);
        Assert.Equal(1024, sent.BodyBytes.Length);
        Assert.False(sent.Headers.ContainsKey("Cookie"));
        Assert.False(sent.Headers.ContainsKey("Authorization"));
        Assert.False(sent.Headers.ContainsKey("X-ControlID-Proxy-Key"));
        var nonce = sent.Headers["X-ControlID-Nonce"];
        Assert.NotEqual("replace", nonce);
        Assert.Equal(CallbackSignatureCanonicalizer.ComputeSignature(key, "POST", "/notify", "?page=1",
            sent.Headers["X-ControlID-Timestamp"], nonce, sent.BodyBytes), sent.Headers["X-ControlID-Signature"]);
        handler.EnqueueJson(new string('x', 1025));
        Assert.Equal(502, await Send());
        var pipe = new System.IO.Pipelines.Pipe();
        await pipe.Writer.WriteAsync(new byte[1025], TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();
        var streamed = new StreamContent(pipe.Reader.AsStream());
        Assert.Null(streamed.Headers.ContentLength);
        handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = streamed });
        Assert.Equal(502, await Send());
        foreach (var size in new[] { 1024, 1025 })
        {
            var chunks = new ChunkedResponse(size);
            handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StreamContent(chunks) });
            Assert.Equal(size == 1024 ? 202 : 502, await Send());
            Assert.False(chunks.CanRead);
        }
        Assert.Equal(200, await Send());
        Assert.Empty(handler.Requests.Last().BodyBytes);
        Assert.NotEqual(nonce, handler.Requests.Last().Headers["X-ControlID-Nonce"]);

        handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.Accepted)
        {
            Content = new ByteArrayContent([1, 2, 3])
        });
        var forwarded = await app.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Method = "GET";
            context.Request.Path = "/notify";
            context.Request.Headers["X-ControlID-Proxy-Key"] = inbound;
        }, TestContext.Current.CancellationToken);
        Assert.Equal(202, forwarded.Response.StatusCode);
        Assert.Null(forwarded.Response.ContentType);
        using var body = new MemoryStream();
        await forwarded.Response.Body.CopyToAsync(body, TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 1, 2, 3 }, body.ToArray());

        Assert.Equal(200, await Send(size: 0, query: "??page=1"));
        var repeated = handler.Requests.Last();
        Assert.Equal("https://example.invalid/notify??page=1", repeated.Url);
        Assert.Equal(CallbackSignatureCanonicalizer.ComputeSignature(key, "POST", "/notify", "??page=1",
            repeated.Headers["X-ControlID-Timestamp"], repeated.Headers["X-ControlID-Nonce"], repeated.BodyBytes),
            repeated.Headers["X-ControlID-Signature"]);

        handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CanceledResponse()) });
        Assert.Equal(502, await Send());

        var stalled = new System.IO.Pipelines.Pipe();
        handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stalled.Reader.AsStream()) });
        try
        {
            Assert.Equal(504, await Send().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        }
        finally
        {
            await stalled.Writer.CompleteAsync();
        }
    }
}
