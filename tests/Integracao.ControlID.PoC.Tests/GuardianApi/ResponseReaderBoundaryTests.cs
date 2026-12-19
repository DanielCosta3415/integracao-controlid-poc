using System.Net.Http.Headers;
using System.Text;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public sealed class ResponseReaderBoundaryTests
{
    private const string Device = "http://device.test:8080";
    private const string AddressKey = "ControlID_DeviceAddress";

    [Fact]
    public async Task UnknownLength_AtLimit_ReturnsAllFragments()
    {
        byte[] bytes = [0, 255, 2, 3, 4];
        using var content = new StreamContent(new FragmentedStream(bytes));
        Assert.Null(content.Headers.ContentLength);

        var result = await OfficialApiResponseBodyReader.ReadAsync(content, bytes.Length, TestContext.Current.CancellationToken);

        Assert.Equal(bytes, result);
    }

    [Fact]
    public async Task UnknownLength_RejectsCumulativeOverflow()
    {
        using var content = new StreamContent(new FragmentedStream([1, 2, 3, 4, 5]));
        Assert.Null(content.Headers.ContentLength);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OfficialApiResponseBodyReader.ReadAsync(content, 4, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task KnownLength_RejectsTrailingBytesEvenWithinConfiguredLimit(int declared)
    {
        using var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentLength = declared;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OfficialApiResponseBodyReader.ReadAsync(content, 8, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Copy_RejectsOversizedDeclarationBeforeWritingEvenWhenBodyFits()
    {
        using var content = new ByteArrayContent([1]);
        content.Headers.ContentLength = 5;
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OfficialApiResponseBodyReader.CopyToAsync(content, destination, 4, TestContext.Current.CancellationToken));

        Assert.Equal(0L, destination.Length);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("application/problem+JSON", false)]
    [InlineData("application/soap+XML", false)]
    [InlineData("TEXT/plain", false)]
    [InlineData("image/png", true)]
    public void BinaryClassification_RespectsTextTypesAndMissingHeaders(string type, bool binary)
    {
        Assert.Equal(binary, OfficialApiResponseBodyReader.IsBinaryContentType(type));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("x-unknown-synthetic-charset")]
    public void DecodeText_MissingTypeOrUnsupportedCharset_FallsBackToUtf8(string? charset)
    {
        const string value = "a\u00e7\u00e3o";
        using var content = new ByteArrayContent([]);
        if (charset != null)
            content.Headers.ContentType = new MediaTypeHeaderValue("text/plain") { CharSet = charset };

        Assert.Equal(value, OfficialApiResponseBodyReader.DecodeText(content, Encoding.UTF8.GetBytes(value)));
    }

    [Fact]
    public void DecodeText_HonorsQuotedCharset()
    {
        using var content = new ByteArrayContent([]);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/plain; charset=\"iso-8859-1\"");

        Assert.Equal("\u00e9", OfficialApiResponseBodyReader.DecodeText(content, [0xe9]));
    }

    [Fact]
    public async Task UnknownEndpoint_AllInvocationModesFailWithoutSendingOrStartingStream()
    {
        const string missing = "synthetic-missing-endpoint";
        using var handler = new RecordingHttpMessageHandler();
        var service = OfficialApiTestFactory.Create(new DefaultHttpContext { Session = new TestSession() }, handler);
        using var destination = new MemoryStream();
        var token = TestContext.Current.CancellationToken;

        var direct = await service.InvokeDirectAsync(missing, Device, cancellationToken: token);
        var binary = await service.InvokeBinaryAsync(missing, new byte[] { 1 }, cancellationToken: token);
        var streamed = await service.InvokeToStreamAsync(missing, destination,
            (_, _) => throw new InvalidOperationException("Unexpected response headers."), cancellationToken: token);

        Assert.All(new[] { direct, binary, streamed }, result =>
        {
            Assert.False(result.Success);
            Assert.Contains(missing, result.ErrorMessage);
        });
        Assert.Empty(handler.Requests);
        Assert.Equal(0L, destination.Length);
    }

    [Fact]
    public void Session_RejectsEmptyTokenAndDifferentPortWithoutReplacingExistingBinding()
    {
        using var handler = new RecordingHttpMessageHandler();
        var context = new DefaultHttpContext { Session = new TestSession() };
        context.Session.SetString(AddressKey, Device);
        var service = OfficialApiTestFactory.Create(context, handler);
        service.SetDeviceSession(Device, "synthetic");

        Assert.Throws<InvalidOperationException>(() => service.SetDeviceSession(Device, "  "));
        Assert.Throws<InvalidOperationException>(() => service.SetDeviceSession("http://device.test:8081", "other"));
        service.InvalidateDeviceSessionOnDestinationChange(Device);
        Assert.Equal("synthetic", service.GetSessionString());

        context.Session.Remove("ControlID_SessionString");
        Assert.False(service.TryGetConnection(out var address, out var session));
        Assert.Equal(Device, address);
        Assert.Empty(session);
        service.InvalidateDeviceSessionOnDestinationChange(Device);
        Assert.Null(context.Session.GetString("ControlID_SessionDeviceOrigin"));
    }

    [Fact]
    public void Session_MissingCurrentAddressPreventsTokenReuseAndClearsBinding()
    {
        using var handler = new RecordingHttpMessageHandler();
        var context = new DefaultHttpContext { Session = new TestSession() };
        context.Session.SetString(AddressKey, Device);
        var service = OfficialApiTestFactory.Create(context, handler);
        service.SetDeviceSession(Device, "synthetic");
        Assert.Equal("synthetic", service.GetSessionStringForDevice(Device));

        context.Session.Remove(AddressKey);
        Assert.Empty(service.GetSessionStringForDevice(Device));
        service.InvalidateDeviceSessionOnDestinationChange(Device);
        Assert.Null(context.Session.GetString("ControlID_SessionDeviceOrigin"));
        Assert.Null(context.Session.GetString("ControlID_SessionString"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void MissingHttpContext_ReportsDisconnectedAndRejectsBinding()
    {
        using var handler = new RecordingHttpMessageHandler();
        var service = new OfficialControlIdApiService(
            new EmptyAccessor(), new OfficialApiCatalogService(),
            OfficialApiTestFactory.CreateInvoker(new DefaultHttpContext(), handler),
            new ControlIdInputSanitizer(), NullLogger<OfficialControlIdApiService>.Instance);

        Assert.False(service.TryGetConnection(out var address, out var session));
        Assert.Empty(address);
        Assert.Empty(session);
        Assert.Throws<InvalidOperationException>(() => service.SetDeviceSession(Device, "synthetic"));
        service.ClearDeviceSession();
    }

    private sealed class EmptyAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(2, buffer.Length)], cancellationToken);
    }
}
