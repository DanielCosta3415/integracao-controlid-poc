extern alias ControlIdDeviceStub;

using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Stub = ControlIdDeviceStub::StubRuntimeState;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class ConnectedApplicationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Logo_upload_distinguishes_invalid_file_from_missing_confirmation(bool valid, bool lost)
    {
        const string path = "/Logo/Upload";
        const string endpoint = "/logo_change.fcgi";
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        using var app = WithDevice(factory, runtime, loseResponseAt: lost ? endpoint : null);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        var form = PostForm(await Page(client, path), path);
        using var body = new MultipartFormDataContent();
        body.Add(new StringContent(AntiforgeryToken(form)), "__RequestVerificationToken");
        body.Add(new StringContent("2"), "Id");
        var file = new ByteArrayContent(valid ? runtime.Device.PngBytes : [1, 2, 3]);
        file.Headers.ContentType = new("image/png");
        body.Add(file, "LogoFile", "synthetic.png");
        using var response = await client.PostAsync(FormAction(form), body, _token);
        var accepted = valid && !lost;
        Assert.Equal(accepted ? HttpStatusCode.Redirect : HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(accepted ? await Page(client, "/Logo") : await response.Content.ReadAsStringAsync(_token));
        Assert.Contains(accepted ? "slot 2 enviado com sucesso" : lost ? "Envio não confirmado" : "PNG válido", html);
        Assert.DoesNotContain("private-transport-marker", html);
        Assert.DoesNotContain("slot 2 enviado com sucesso", await Page(client, "/Logo"));
        Assert.Equal(valid ? 1 : 0, _devicePosts.Count(post => post == endpoint));
    }

    [Theory]
    [InlineData(null, "false", false)]
    [InlineData("false", null, false)]
    [InlineData("invalid", "false", false)]
    [InlineData("true", "invalid", false)]
    [InlineData("false", "false", true)]
    [InlineData("false", null, false, "model.")]
    [InlineData("invalid", "false", false, "model.")]
    [InlineData("true", "false", true, "model.")]
    public async Task Vpn_write_requires_explicit_boolean_fields(string? enabled, string? login, bool accepted, string prefix = "")
    {
        using var factory = new PocWebApplicationFactory();
        using var app = WithDevice(factory, new Stub());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        const string path = "/System/Vpn";
        var form = PostForm(await Page(client, path), path);
        var password = Guid.NewGuid().ToString("N");
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(form),
            [prefix + "Password"] = password
        };
        if (enabled != null)
            fields[prefix + "Enabled"] = enabled;
        if (login != null)
            fields[prefix + "LoginEnabled"] = login;
        _devicePosts.Clear();
        using var response = await client.PostAsync(path, new FormUrlEncodedContent(fields), _token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(_token));
        Assert.DoesNotContain(password, html);
        Assert.Contains(accepted ? "OpenVPN atualizadas com sucesso" : "Informe os dois indicadores", html);
        Assert.Equal(accepted ? 1 : 0, _devicePosts.Count(p => p == "/set_vpn_information.fcgi"));
    }

    [Theory]
    [InlineData("/System/Network", "/System/UploadSslCertificate", "CertificateFile", "/ssl_certificate_change.fcgi", "Certificado SSL enviado com sucesso")]
    [InlineData("/System/Vpn", "/System/UploadVpnFile", "VpnFile", "/set_vpn_file.fcgi", "Arquivo OpenVPN enviado com sucesso")]
    [InlineData("/AdvancedOfficial/FacialEnroll", "/AdvancedOfficial/TestImage", "TestFile", "/user_test_image.fcgi", "Teste facial executado com sucesso")]
    [InlineData("/AdvancedOfficial/FacialEnroll", "/AdvancedOfficial/SetImageList", "BatchFiles", "/user_set_image_list.fcgi", "Lote de fotos enviado com sucesso")]
    [InlineData("/ProductSpecific", "/ProductSpecific/UploadSipAudio", "SipAudioFile", "/set_pjsip_audio_message.fcgi", "Áudio customizado do SIP enviado com sucesso")]
    [InlineData("/ProductSpecific", "/ProductSpecific/UploadAccessAudio", "AccessAudioFile", "/set_audio_access_message.fcgi", "Áudio do evento 'authorized' enviado com sucesso")]
    public async Task MultipartForm_RequiresAntiforgeryAndForwardsFileOnce(
        string page, string action, string field, string endpoint, string feedback)
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        var uploads = new List<(string? Type, byte[] Body, string FileType, string Event)>();
        using var app = WithDevice(factory, runtime, (request, bytes) =>
        {
            if (request.Path == endpoint && request.Method == "POST")
                uploads.Add((request.ContentType, bytes, request.Query["file_type"].ToString(), request.Query["event"].ToString()));
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var password = await ConnectAdministratorAsync(client);
        var form = PostForm(await Page(client, page), action);
        Assert.Contains("multipart/form-data", form);
        Assert.Contains($"name=\"{field}\"", form);
        var (fileName, mime, content) = field switch
        {
            "CertificateFile" => ("fixture.pem", "text/plain", "-----BEGIN CERTIFICATE-----\nZmFrZQ==\n-----END CERTIFICATE-----"u8.ToArray()),
            "VpnFile" => ("fixture.ovpn", "text/plain", "client\nproto udp\n# private-vpn-fixture"u8.ToArray()),
            "TestFile" or "BatchFiles" => ("fixture.png", "image/png", runtime.Device.PngBytes),
            _ => ("fixture.wav", "audio/wav", runtime.Device.WavBytes)
        };

        MultipartFormDataContent CreateBody(bool includeToken)
        {
            var body = new MultipartFormDataContent();
            if (includeToken)
                body.Add(new StringContent(AntiforgeryToken(form)), "__RequestVerificationToken");
            if (field == "BatchFiles")
                body.Add(new StringContent("1"), "UserIdsCsv");
            if (field == "AccessAudioFile")
                body.Add(new StringContent("authorized"), "AccessAudioEvent");
            var file = new ByteArrayContent(content);
            file.Headers.ContentType = new(mime);
            body.Add(file, field, fileName);
            return body;
        }

        void AssertPrivate(string result)
        {
            Assert.DoesNotContain(runtime.Device.Session, result);
            Assert.DoesNotContain(password, result);
            Assert.DoesNotContain(Convert.ToBase64String(content), result);
            Assert.DoesNotContain("ZmFrZQ==", result);
            Assert.DoesNotContain("private-vpn-fixture", result);
        }

        _devicePosts.Clear();
        using var missingToken = CreateBody(false);
        using var denied = await client.PostAsync(action, missingToken, _token);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Empty(_devicePosts);

        using var valid = CreateBody(true);
        using var response = await client.PostAsync(action, valid, _token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(_token));
        Assert.Contains(feedback, html);
        AssertPrivate(html);
        // The audio screens refresh read-only state after a successful upload.
        string[] expectedPosts = field switch
        {
            "SipAudioFile" => [endpoint, "/has_pjsip_audio_message.fcgi"],
            "AccessAudioFile" => [endpoint, "/get_configuration.fcgi", "/has_audio_access_messages.fcgi"],
            _ => [endpoint]
        };
        Assert.Equal(expectedPosts, _devicePosts.ToArray());

        var posted = Assert.Single(uploads);
        if (field == "BatchFiles")
        {
            Assert.StartsWith("application/json", posted.Type);
            using var document = JsonDocument.Parse(posted.Body);
            var image = Assert.Single(document.RootElement.GetProperty("user_images").EnumerateArray());
            Assert.Equal(1L, image.GetProperty("user_id").GetInt64());
            Assert.Equal(content, image.GetProperty("image").GetBytesFromBase64());
        }
        else
        {
            Assert.Equal("application/octet-stream", posted.Type);
            Assert.Equal(content, posted.Body);
        }
        if (field == "VpnFile")
            Assert.Equal("config", posted.FileType);
        if (field == "AccessAudioFile")
            Assert.Equal("authorized", posted.Event);

        // Simulate a device-side refusal without changing the form or the authenticated session.
        runtime.ConfigureScenario("forbidden", endpoint: endpoint);
        uploads.Clear();
        _devicePosts.Clear();
        using var refused = CreateBody(true);
        using var failure = await client.PostAsync(action, refused, _token);
        Assert.Equal(HttpStatusCode.OK, failure.StatusCode);
        var error = WebUtility.HtmlDecode(await failure.Content.ReadAsStringAsync(_token));
        Assert.Single(uploads);
        Assert.Contains("alert-danger", error);
        Assert.DoesNotContain(feedback, error);
        AssertPrivate(error);
        Assert.Equal(endpoint, Assert.Single(_devicePosts));
    }

    [Theory]
    [InlineData("22,11", true)]
    [InlineData("22", false)]
    [InlineData("22,11,33", false)]
    public async Task ImageBatch_MatchesEachFileByPositionOrRejectsWholeBatch(string ids, bool accepted)
    {
        using var factory = new PocWebApplicationFactory();
        var runtime = new Stub();
        var batches = new List<byte[]>();
        using var app = WithDevice(factory, runtime, (request, bytes) =>
        {
            if (request.Path == "/user_set_image_list.fcgi")
                batches.Add(bytes);
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await ConnectAdministratorAsync(client);
        const string action = "/AdvancedOfficial/SetImageList";
        var form = PostForm(await Page(client, "/AdvancedOfficial/FacialEnroll"), action);
        using var body = new MultipartFormDataContent();
        body.Add(new StringContent(AntiforgeryToken(form)), "__RequestVerificationToken");
        body.Add(new StringContent(ids), "UserIdsCsv");
        var first = runtime.Device.PngBytes;
        byte[] second = [0xff, 0xd8, 0xff, 0xd9]; // Synthetic signature, not a photo.
        body.Add(new ByteArrayContent(first), "BatchFiles", "z.png");
        body.Add(new ByteArrayContent(second), "BatchFiles", "a.jpg");

        using var response = await client.PostAsync(action, body, _token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(_token));
        if (!accepted)
        {
            Assert.Empty(batches);
            Assert.Contains("quantidade de IDs", html);
            return;
        }

        Assert.Contains("Lote de fotos enviado com sucesso", html);
        using var json = JsonDocument.Parse(Assert.Single(batches));
        var items = json.RootElement.GetProperty("user_images");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal(22, items[0].GetProperty("user_id").GetInt32());
        Assert.Equal(first, items[0].GetProperty("image").GetBytesFromBase64());
        Assert.Equal(11, items[1].GetProperty("user_id").GetInt32());
        Assert.Equal(second, items[1].GetProperty("image").GetBytesFromBase64());
    }
}
