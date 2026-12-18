using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Services.ControlIDApi;

namespace Integracao.ControlID.PoC.Tests.Services.ControlIDApi;

public sealed class BinaryDownloadContractTests
{
    private readonly OfficialApiBinaryFileResultFactory _factory = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Base64Response_DecodesOnlyWhenRawBytesAreMissingOrEmpty(bool empty)
    {
        var result = _factory.Create(new OfficialApiInvocationResult
        {
            ResponseBodyIsBase64 = true,
            ResponseBytes = empty ? [] : null,
            ResponseBody = "AP8=",
            ResponseContentType = "bad type"
        }, "fixture.bin", "invalid type");
        Assert.Equal(new byte[] { 0, 255 }, result.FileContents);
        Assert.Equal("application/octet-stream", result.ContentType);
        Assert.Equal("fixture.bin", result.FileDownloadName);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "")]
    [InlineData(false, null)]
    [InlineData(false, "")]
    public void EmptyResponse_ReturnsZeroBytesWithFallbackMediaType(bool binary, string? body)
    {
        var result = _factory.Create(new OfficialApiInvocationResult
        {
            ResponseBodyIsBase64 = binary,
            ResponseBody = body!
        }, "fixture.txt", "text/plain; charset=utf-8");
        Assert.Empty(result.FileContents);
        Assert.Equal("text/plain", result.ContentType);
    }

    [Fact]
    public void RawBytes_WinOverInvalidBase64ButMalformedBase64AloneIsRejected()
    {
        var response = new OfficialApiInvocationResult
        {
            ResponseBodyIsBase64 = true,
            ResponseBody = "invalid!",
            ResponseBytes = [1, 2, 3]
        };
        var result = _factory.Create(response, "fixture.png", "image/png");
        Assert.Equal(new byte[] { 1, 2, 3 }, result.FileContents);
        response.ResponseBytes = null;
        Assert.Throws<FormatException>(() => _factory.Create(response, "fixture.png", "image/png"));
    }
}
