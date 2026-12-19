using System.Net;
using System.Text;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.Tests.GuardianApi;
using Integracao.ControlID.PoC.ViewModels.Logo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class UploadBoundaryTests
{
    private readonly UploadedFileBase64Encoder _encoder = new();

    [Fact]
    public async Task Missing_file_preserves_the_callers_message()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _encoder.ReadBytesAsync(null, "Missing file"));
        Assert.Equal("Missing file", error.Message);
    }

    [Fact]
    public async Task Actual_stream_size_overrides_underreported_length_and_closes_stream_on_failure()
    {
        const int limit = 512 * 1024;
        using var stream = new MemoryStream(new byte[limit + 1]);
        var file = new StreamUpload(stream, declaredLength: 1);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _encoder.ReadBytesAsync(file, "Missing file", limit));

        Assert.Contains("0.5 MB", error.Message);
        Assert.False(stream.CanRead);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(12, "audio/wav; charset=binary")]
    [InlineData(12, "binary/octet-stream")]
    public async Task Validated_read_preserves_exact_wave_header_with_zero_or_inclusive_limit(int limit, string mime)
    {
        var bytes = "RIFF0000WAVE"u8.ToArray();
        using var stream = new MemoryStream(bytes);
        var file = Upload(stream, "sound.WAV", mime);

        var result = await _encoder.ReadValidatedBytesAsync(file, "Missing file", limit, UploadedFileValidation.Wav("Invalid"));

        Assert.Equal(bytes, result);
    }

    [Theory]
    [InlineData("sound", "audio/wav", "RIFF0000WAVE")]
    [InlineData("sound.bin", "audio/wav", "RIFF0000WAVE")]
    [InlineData("sound.wav", "text/plain", "RIFF0000WAVE")]
    [InlineData("sound.wav", "audio/wav", "RIFF0000WAV")]
    [InlineData("sound.wav", "audio/wav", "RIFF0000WEBP")]
    public async Task Validated_read_rejects_invalid_metadata_or_signature(string name, string mime, string body)
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(body));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _encoder.ReadValidatedBytesAsync(Upload(stream, name, mime), "Missing file", 12, UploadedFileValidation.Wav("Invalid WAV")));
        Assert.Equal("Invalid WAV", error.Message);
    }

    [Theory]
    [InlineData("config.zip", "PK\u0003\u0004", true)]
    [InlineData("empty.zip", "PK\u0005\u0006", true)]
    [InlineData("config.zip", "client", false)]
    [InlineData("client.ovpn", "client", true)]
    [InlineData("client.conf", "client\0", false)]
    [InlineData("client.conf", "", false)]
    public void Vpn_validation_distinguishes_archive_signatures_from_text(string name, string body, bool valid)
    {
        var bytes = Encoding.ASCII.GetBytes(body);
        using var stream = new MemoryStream(bytes);
        var file = Upload(stream, name, "application/octet-stream");
        var validation = UploadedFileValidation.OpenVpn("Invalid VPN");

        if (valid)
            validation.Validate(file, bytes);
        else
            Assert.Throws<InvalidOperationException>(() => validation.Validate(file, bytes));
    }

    [Theory]
    [InlineData("folder/logo.PNG", "logo.PNG")]
    [InlineData(" ", "fallback.png")]
    [InlineData("logo", "fallback.png")]
    [InlineData("logo.png.exe", "fallback.png")]
    [InlineData("bad\0name.png", "fallback.png")]
    public void Safe_name_keeps_only_allowed_leaf_names(string name, string expected)
    {
        var validation = UploadedFileValidation.Png("Invalid");
        Assert.Equal(expected, validation.BuildSafeFileName(Upload(Stream.Null, name, "image/png"), "fallback.png"));
    }

    [Fact]
    public void Missing_filename_rejects_png_signature_and_uses_display_fallback()
    {
        byte[] pngHeader = [137, 80, 78, 71, 13, 10, 26, 10];
        using var stream = new MemoryStream(pngHeader);
        var file = Upload(stream, null!, "image/png");
        var validation = UploadedFileValidation.Png("Invalid PNG");
        validation.Validate(Upload(stream, "logo.png", "image/png"), pngHeader);

        var error = Assert.Throws<InvalidOperationException>(() => validation.Validate(file, pngHeader));

        Assert.Equal(validation.InvalidMessage, error.Message);
        Assert.Equal("fallback.png", validation.BuildSafeFileName(file, "fallback.png"));
    }

    [Theory]
    [InlineData(116, true)]
    [InlineData(117, false)]
    public void Safe_name_limit_includes_extension(int stemLength, bool accepted)
    {
        var name = new string('a', stemLength) + ".png";
        var file = Upload(Stream.Null, name, "image/png");
        Assert.Equal(accepted ? name : "fallback.png", UploadedFileValidation.Png("Invalid").BuildSafeFileName(file, "fallback.png"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Invalid_model_or_missing_logo_returns_form_without_sending(bool bindingError)
    {
        var scenario = new DeviceScenario();
        var controller = ControllerFor(scenario);
        var model = new LogoUploadViewModel();
        if (bindingError)
            controller.ModelState.AddModelError(nameof(model.Id), "Invalid slot");

        Assert.Same(model, DeviceScenario.Model<LogoUploadViewModel>(await controller.Upload(model)));
        Assert.Equal(1, controller.ModelState.ErrorCount);
        var key = bindingError ? nameof(model.Id) : string.Empty;
        var error = Assert.Single(controller.ModelState[key]!.Errors);
        Assert.Contains(bindingError ? "Invalid slot" : "Selecione um arquivo", error.ErrorMessage);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Logo_read_failure_returns_safe_retry_message_without_sending()
    {
        var scenario = new DeviceScenario();
        var controller = ControllerFor(scenario);
        using var stream = new FailingStream();
        var model = new LogoUploadViewModel { LogoFile = new StreamUpload(stream, 8) };

        Assert.Same(model, DeviceScenario.Model<LogoUploadViewModel>(await controller.Upload(model)));
        var error = Assert.Single(controller.ModelState[string.Empty]!.Errors);
        Assert.Contains("Erro de leitura", error.ErrorMessage);
        Assert.DoesNotContain("internal-marker", error.ErrorMessage);
        Assert.False(stream.CanRead);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Lost_session_feature_during_slot_lookup_does_not_expose_exception()
    {
        var scenario = new DeviceScenario();
        var controller = ControllerFor(scenario);
        scenario.Context.Features.Set<ISessionFeature>(null);

        Assert.IsType<NotFoundResult>(await controller.Details(2));
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Logo_upload_context_failure_after_file_validation_does_not_expose_details()
    {
        var scenario = new DeviceScenario();
        using var controller = ControllerFor(scenario);
        scenario.Context.Features.Set<IHttpRequestLifetimeFeature>(new UnavailableLifetime());
        using var stream = new MemoryStream([137, 80, 78, 71, 13, 10, 26, 10]);
        var model = new LogoUploadViewModel { LogoFile = Upload(stream, "fixture.png", "image/png") };
        Assert.Same(model, DeviceScenario.Model<LogoUploadViewModel>(await controller.Upload(model)));
        var message = Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage;
        Assert.Contains("Envio não confirmado", message);
        Assert.DoesNotContain("internal-marker", message);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Delete_context_failure_redirects_with_safe_error_before_dispatch()
    {
        var scenario = new DeviceScenario();
        var controller = ControllerFor(scenario);
        scenario.Context.Features.Set<IHttpRequestLifetimeFeature>(new UnavailableLifetime());

        var redirect = Assert.IsType<RedirectToActionResult>(await controller.DeleteConfirmed(3));

        Assert.Equal(nameof(LogoController.Index), redirect.ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        var message = Assert.IsType<string>(controller.TempData["StatusMessage"]);
        Assert.Contains("Erro ao excluir logo", message);
        Assert.DoesNotContain("internal-marker", message);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData(null, "png", "image/png")]
    [InlineData("image/jpeg", "jpg", "image/jpeg")]
    [InlineData("image/bmp", "bmp", "image/bmp")]
    public async Task Download_respects_declared_type_and_defaults_to_png(string? supplied, string extension, string expected)
    {
        var scenario = new DeviceScenario();
        using var output = new MemoryStream();
        scenario.Context.Response.Body = output;
        byte[] bytes = extension switch
        {
            "jpg" => [255, 216, 255, 224],
            "bmp" => [66, 77, 0, 0],
            _ => [137, 80, 78, 71, 13, 10, 26, 10]
        };
        var content = new ByteArrayContent(bytes);
        if (supplied != null)
            content.Headers.ContentType = new(supplied);
        scenario.Handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content
        });

        Assert.IsType<EmptyResult>(await ControllerFor(scenario).Download(5));
        Assert.Contains($"logo_slot_5.{extension}", scenario.Context.Response.Headers.ContentDisposition.ToString());
        Assert.Equal(expected, scenario.Context.Response.ContentType);
        Assert.Equal(bytes, output.ToArray());
    }

    [Fact]
    public async Task Failed_download_aborts_already_started_response_instead_of_writing_a_404()
    {
        var scenario = new DeviceScenario();
        var lifetime = new RequestLifetime();
        scenario.Context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        scenario.Context.Features.Set<IHttpResponseFeature>(new StartedResponse());
        scenario.Handler.EnqueueJson("{}", HttpStatusCode.NotFound);

        Assert.IsType<EmptyResult>(await ControllerFor(scenario).Download(2));
        Assert.True(lifetime.Aborted);
        Assert.Single(scenario.Handler.Requests);
    }

    private LogoController ControllerFor(DeviceScenario scenario) =>
        scenario.Attach(new LogoController(scenario.Api, _encoder, NullLogger<LogoController>.Instance));

    private static FormFile Upload(Stream stream, string name, string mime) =>
        new(stream, 0, stream.Length, "file", name) { Headers = new HeaderDictionary(), ContentType = mime };

    // FormFile normally truncates reads to Length, masking an inconsistent upload.
    private sealed class StreamUpload(Stream source, long declaredLength)
        : FormFile(Stream.Null, 0, declaredLength, "LogoFile", "logo.png"), IFormFile
    {
        Stream IFormFile.OpenReadStream() => source;
    }

    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("internal-marker"));
    }

    private sealed class StartedResponse : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private sealed class UnavailableLifetime : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted
        {
            get => throw new IOException("internal-marker");
            set => throw new NotSupportedException();
        }

        public void Abort() => throw new NotSupportedException();
    }

    private sealed class RequestLifetime : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public bool Aborted { get; private set; }
        public void Abort() => Aborted = true;
    }
}
