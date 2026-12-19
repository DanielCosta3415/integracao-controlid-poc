using System.Text;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Callbacks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.Services.Callbacks;

public class CallbackRequestBodyReaderTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Nonpositive_limit_still_caps_unknown_length_streams_at_one_mebibyte(int limit)
    {
        const int maximum = 1024 * 1024;
        var reader = CreateReader(options => options.MaxBodyBytes = limit);
        var request = CreateRequest(new string('a', maximum), "text/plain");
        request.ContentLength = null;
        var accepted = await reader.ReadAsync(request, TestContext.Current.CancellationToken);
        Assert.True(accepted.IsSuccessful);
        Assert.Equal(maximum, accepted.RawBody.Length);
        Assert.Equal(0, request.Body.Position);

        var oversized = CreateRequest(new string('a', maximum + 1), "text/plain");
        oversized.ContentLength = null;
        var rejected = await reader.ReadAsync(oversized, TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, rejected.StatusCode);
        Assert.Empty(rejected.RawBody);
        Assert.Empty(rejected.Body);
    }

    [Fact]
    public async Task ReadAsync_ReturnsUtf8Payload_ForJsonRequests()
    {
        var reader = CreateReader();
        var request = CreateRequest("{\"ping\":true}", "application/json");

        var result = await reader.ReadAsync(request, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccessful);
        Assert.Equal("{\"ping\":true}", result.Body);
        Assert.Equal(Encoding.UTF8.GetBytes("{\"ping\":true}"), result.RawBody);
        Assert.Equal(0, request.Body.Position);
    }

    [Fact]
    public async Task ReadAsync_ReturnsBase64Payload_ForBinaryRequests()
    {
        var reader = CreateReader();
        var bytes = new byte[] { 0xff, 0xfe, 0x00, 0x80 };
        var request = CreateBinaryRequest(bytes, "application/octet-stream");

        var result = await reader.ReadAsync(request, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccessful);
        Assert.Equal("//4AgA==", result.Body);
        Assert.Equal(bytes, result.RawBody);
    }

    [Fact]
    public async Task ReadAsync_Rejects_Request_When_StreamExceedsConfiguredLimit()
    {
        var reader = CreateReader(options => options.MaxBodyBytes = 4);
        var request = CreateRequest("payload-too-large", "text/plain");
        request.ContentLength = null;

        var result = await reader.ReadAsync(request, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccessful);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, result.StatusCode);
    }

    private static CallbackRequestBodyReader CreateReader(Action<CallbackSecurityOptions>? configure = null)
    {
        var options = new CallbackSecurityOptions();
        configure?.Invoke(options);
        return new CallbackRequestBodyReader(Microsoft.Extensions.Options.Options.Create(options));
    }

    private static HttpRequest CreateRequest(string content, string contentType)
    {
        var context = new DefaultHttpContext();
        var bytes = Encoding.UTF8.GetBytes(content);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.ContentType = contentType;
        return context.Request;
    }

    private static HttpRequest CreateBinaryRequest(byte[] bytes, string contentType)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.ContentType = contentType;
        return context.Request;
    }
}
