using System.Text.Json;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Callbacks;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.Services.ProductSpecific;
using Integracao.ControlID.PoC.ViewModels.ProductSpecific;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public sealed class ServiceResidualTests
{
    [Fact]
    public async Task DefaultStreamingAdapter_RefusesDownloadWithoutCommittingHeadersOrBytes()
    {
        IOfficialControlIdApiService api = new AudioAdapter(null);
        using var destination = new MemoryStream();

        var result = await api.InvokeToStreamAsync("get-pjsip-audio-message", destination,
            (_, _) => throw new InvalidOperationException("Unexpected response headers."),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(501, result.StatusCode);
        Assert.NotEmpty(result.ErrorMessage);
        Assert.Empty(destination.ToArray());
        Assert.True(destination.CanWrite);
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("""{"authorized":null,"use_mask":[]}""", false, false)]
    [InlineData("""{"authorized":2147483648,"use_mask":"TRUE"}""", false, true)]
    [InlineData("""{"authorized":1,"use_mask":true}""", true, true)]
    public async Task CheckAccessAudio_PreservesSnapshotOnlyWhenDocumentAbsent(
        string? json, bool authorized, bool useMask)
    {
        var api = new AudioAdapter(json);
        var reader = new ProductSpecificJsonReader();
        var service = new ProductSpecificCommandService(
            api, new ProductSpecificConfigurationPayloadFactory(),
            new ProductSpecificSnapshotService(api, reader), reader,
            new OfficialApiResultPresentationService(), new UploadedFileBase64Encoder(),
            NullLogger<ProductSpecificCommandService>.Instance);
        var model = new ProductSpecificViewModel { AccessAudioHasAuthorized = true };

        await service.CheckAccessAudioAsync(model);

        Assert.Equal("has-audio-access-messages", api.RequestedEndpoint);
        Assert.Equal("success", model.ResultStatusType);
        Assert.Equal(authorized, model.AccessAudioHasAuthorized);
        Assert.Equal(useMask, model.AccessAudioHasUseMask);
    }

    [Fact]
    public async Task EmptyCallback_DoesNotReadBeyondDeclaredLength()
    {
        var reader = new CallbackRequestBodyReader(
            Microsoft.Extensions.Options.Options.Create(new CallbackSecurityOptions()));
        var request = new DefaultHttpContext().Request;
        using var stream = new MemoryStream([42]);
        request.Body = stream;
        request.ContentLength = 0;

        var result = await reader.ReadAsync(request, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccessful);
        Assert.Empty(result.RawBody);
        Assert.Empty(result.Body);
        Assert.Equal(0L, stream.Position);
    }

    [Fact]
    public void TextCallback_PreservesUtf8BytesIncludingLineEndings()
    {
        const string body = "a\u00e7\u00e3o\r\n";
        var result = CallbackRequestBodyReadResult.Success(body);

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(body, result.Body);
        Assert.Equal(new byte[] { 97, 195, 167, 195, 163, 111, 13, 10 }, result.RawBody);
    }

    [Fact]
    public void Documentation_ResolvesNestedArrayFieldByLeafName()
    {
        var catalog = new OfficialApiDocumentationSeedCatalog();
        var description = catalog.LookupDescription("values[].ID[]");

        Assert.Equal(catalog.LookupDescription("id"), description);
        Assert.NotEqual(catalog.LookupDescription("unknown_field"), description);
    }

    [Fact]
    public void Paging_PreservesExplicitWindowAndRejectsArrayRequests()
    {
        var request = OfficialObjectPaging.ApplyRequest("""{"limit":5,"offset":0}""", 3);
        using var document = JsonDocument.Parse(request);
        Assert.Equal(5, document.RootElement.GetProperty("limit").GetInt32());
        Assert.Equal(0, document.RootElement.GetProperty("offset").GetInt32());
        Assert.Throws<InvalidOperationException>(() => OfficialObjectPaging.ApplyRequest("[]", 1));
    }

    [Fact]
    public void Paging_NonObjectResponseClearsPreviousNextPageFlag()
    {
        var context = new DefaultHttpContext();
        context.Items[OfficialObjectPaging.HasNextPageItemKey] = true;
        var payload = new OfficialApiJsonPayload(JsonSerializer.SerializeToElement(new[] { 1, 2 }));

        var result = OfficialObjectPaging.ApplyResponse(payload, -1, context);

        Assert.Same(payload, result);
        Assert.Equal(1, context.Items[OfficialObjectPaging.CurrentPageItemKey]);
        Assert.False(Assert.IsType<bool>(context.Items[OfficialObjectPaging.HasNextPageItemKey]));
    }

    [Fact]
    public async Task Download_RejectsEmptyFileBeforeSettingHeaders()
    {
        var response = new DefaultHttpContext().Response;
        await Assert.ThrowsAsync<InvalidDataException>(() => OfficialApiDownloadResponse.ApplyAsync(
            response, new OfficialApiStreamMetadata(200, "audio/wav", 0), "tone.wav", "audio/wav").AsTask());

        Assert.Empty(response.Headers);
    }

    [Theory]
    [InlineData("audio/wav; version=1", "audio/wav")]
    [InlineData("invalid", "application/octet-stream")]
    public async Task Download_InvalidMediaTypeUsesFallbackWithoutInventingLength(string fallback, string expected)
    {
        var response = new DefaultHttpContext().Response;
        await OfficialApiDownloadResponse.ApplyAsync(response,
            new OfficialApiStreamMetadata(200, "bad type", null), "folder/tone.wav", fallback);

        Assert.Equal(expected, response.ContentType);
        Assert.Null(response.ContentLength);
        Assert.Contains("tone.wav", response.Headers.ContentDisposition.ToString());
        Assert.DoesNotContain("folder", response.Headers.ContentDisposition.ToString());
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("U1lOVEhFVElD", true)]
    public void Presentation_EmptyOrBinaryFailureReportsOnlyStatus(string body, bool binary)
    {
        var service = new OfficialApiResultPresentationService();
        var result = new OfficialApiInvocationResult
        {
            StatusCode = 502,
            ResponseBody = body,
            ResponseBodyIsBase64 = binary
        };

        var error = Assert.Throws<InvalidOperationException>(() => service.EnsureSuccess(result, "Audio"));
        Assert.Equal("Audio (status HTTP 502).", error.Message);
    }

    private sealed class AudioAdapter(string? json) : IOfficialControlIdApiService
    {
        public string? RequestedEndpoint { get; private set; }

        public Task<(OfficialApiInvocationResult Result, OfficialApiJsonPayload? Document)> InvokeJsonAsync(
            string endpointId, object? payload = null, string additionalQuery = "", CancellationToken cancellationToken = default)
        {
            RequestedEndpoint = endpointId;
            var result = new OfficialApiInvocationResult { Success = true, ResponseBody = json ?? "" };
            var document = json is null ? null : new OfficialApiJsonPayload(JsonSerializer.Deserialize<JsonElement>(json));
            return Task.FromResult<(OfficialApiInvocationResult, OfficialApiJsonPayload?)>((result, document));
        }

        public bool TryGetConnection(out string deviceAddress, out string sessionString) => throw new NotSupportedException();
        public string GetDeviceAddress() => throw new NotSupportedException();
        public string GetSessionString() => throw new NotSupportedException();

        public Task<OfficialApiInvocationResult> InvokeAsync(string endpointId, object? payload = null,
            string additionalQuery = "", CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<OfficialApiInvocationResult> InvokeBinaryAsync(string endpointId, ReadOnlyMemory<byte> payload,
            string additionalQuery = "", CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<OfficialApiInvocationResult> InvokeDirectAsync(string endpointId, string deviceAddress,
            string sessionString = "", object? payload = null, string additionalQuery = "",
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<(OfficialApiInvocationResult Result, OfficialApiJsonPayload? Document)> InvokeJsonDirectAsync(
            string endpointId, string deviceAddress, string sessionString = "", object? payload = null,
            string additionalQuery = "", CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
