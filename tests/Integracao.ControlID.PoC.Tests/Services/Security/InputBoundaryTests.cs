using System.Text.Json;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Security;
using Microsoft.AspNetCore.WebUtilities;

namespace Integracao.ControlID.PoC.Tests.Services.Security;

public class InputBoundaryTests
{
    private readonly ControlIdInputSanitizer _sut = new();
    private HttpContent Body(string kind, string? body) =>
        Assert.IsAssignableFrom<HttpContent>(_sut.BuildSanitizedContent(new OfficialApiEndpointDefinition { BodyKind = kind }, body));

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(65535, true)]
    [InlineData(65536, false)]
    public void Port_override_respects_inclusive_range(int port, bool valid)
    {
        Assert.Equal(valid, _sut.TryNormalizeBaseAddress("device.invalid", "http", port, out var url, out var error));
        if (valid)
            Assert.Equal(port, new Uri(url).Port);
        else
        {
            Assert.Empty(url);
            Assert.Contains("65535", error);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Host_policy_rejects_missing_host_even_without_configured_restrictions(string host)
    {
        Assert.False(_sut.IsAllowedDeviceHost(host));
    }

    [Fact]
    public void Global_wildcard_neither_authorizes_other_hosts_nor_masks_an_exact_entry()
    {
        var options = new ControlIdEgressOptions { AllowedDeviceHosts = ["*", "device.invalid"] };
        var sanitizer = new ControlIdInputSanitizer(Microsoft.Extensions.Options.Options.Create(options));
        Assert.True(sanitizer.TryNormalizeBaseAddress("device.invalid", "https", null, out _, out _));
        Assert.False(sanitizer.TryNormalizeBaseAddress("other.invalid", "https", null, out var url, out _));
        Assert.Empty(url);
    }

    [Theory]
    [InlineData(false, " ", true)]
    [InlineData(true, " ", false)]
    [InlineData(false, "*", false)]
    [InlineData(false, "unrelated.invalid", false)]
    [InlineData(false, "  DEVICE.invalid  ", true)]
    public void Optional_host_policy_is_open_only_when_no_nonblank_rule_exists(bool required, string entry, bool expected)
    {
        var options = new ControlIdEgressOptions { RequireAllowedDeviceHosts = required, AllowedDeviceHosts = ["", entry] };
        var sanitizer = new ControlIdInputSanitizer(Microsoft.Extensions.Options.Options.Create(options));
        Assert.Equal(expected, sanitizer.TryNormalizeBaseAddress("device.invalid", "https", null, out var url, out var error));
        if (expected)
            Assert.Equal("device.invalid", new Uri(url).Host);
        else
        {
            Assert.Empty(url);
            Assert.Contains("allowlist", error);
        }
    }

    [Theory]
    [InlineData(" device.invalid ", "DEVICE.invalid", true)]
    [InlineData("*.lab.invalid", "a.lab.invalid", true)]
    [InlineData("*.lab.invalid", "lab.invalid", false)]
    [InlineData("*.lab.invalid", "otherlab.invalid", false)]
    [InlineData("*", "device.invalid", false)]
    [InlineData(" ", "device.invalid", false)]
    public void Required_host_list_accepts_only_explicit_names_and_subdomains(string entry, string host, bool allowed)
    {
        var options = new ControlIdEgressOptions { RequireAllowedDeviceHosts = true, AllowedDeviceHosts = [entry] };
        var sanitizer = new ControlIdInputSanitizer(Microsoft.Extensions.Options.Options.Create(options));
        Assert.Equal(allowed, sanitizer.TryNormalizeBaseAddress(host, "https", null, out var url, out _));
        if (allowed)
            Assert.Equal(host, new Uri(url).Host, ignoreCase: true);
        else
            Assert.Empty(url);
    }

    [Fact]
    public void Session_and_query_enforce_independent_lengths()
    {
        Assert.Empty(_sut.NormalizeSessionString(null));
        var session = new string('a', 2048);
        Assert.Equal(session, _sut.NormalizeSessionString(" " + session));
        Assert.Throws<InvalidOperationException>(() => _sut.NormalizeSessionString(session + "x"));
        Assert.Throws<InvalidOperationException>(() => _sut.NormalizeSessionString("a\nb"));
        var query = "q=" + new string('x', 4094);
        Assert.Equal(query, _sut.NormalizeAdditionalQuery("?" + query));
        Assert.Throws<InvalidOperationException>(() => _sut.NormalizeAdditionalQuery(query + "x"));
    }

    [Fact]
    public async Task Form_json_preserves_types_as_text_and_encodes_separators()
    {
        using var content = Body("form", """{"label":" Ação & B=1 ","n":1.25,"yes":true,"no":false,"empty":null,"items":[1,2]}""");
        Assert.Equal("application/x-www-form-urlencoded", content.Headers.ContentType?.MediaType);
        var fields = QueryHelpers.ParseQuery(await content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(6, fields.Count);
        Assert.Equal("Ação & B=1", fields["label"].ToString());
        Assert.Equal("1.25", fields["n"].ToString());
        Assert.Equal("true", fields["yes"].ToString());
        Assert.Equal("false", fields["no"].ToString());
        Assert.Equal("", fields["empty"].ToString());
        Assert.Equal("[1,2]", fields["items"].ToString());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("  [{\"name\":\"a=b\"}]  ")]
    public void Form_rejects_top_level_json_arrays_instead_of_sending_a_field_name(string raw)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Body("form", raw));
        Assert.Contains("objeto simples", error.Message);
    }

    [Theory]
    [InlineData("[key]=value", "%5Bkey%5D=value")]
    [InlineData("[key]=[value]", "%5Bkey%5D=%5Bvalue%5D")]
    [InlineData("items[]=1", "items%5B%5D=1")]
    [InlineData(" ", "")]
    [InlineData("key=a%26b%3Dc&flag", "key=a%26b%3Dc&flag=")]
    [InlineData("a=1&&a=2", "a=1&a=2")]
    public async Task Form_keeps_repeated_fields_and_escaped_values(string raw, string expected)
    {
        using var content = Body("form", raw);
        Assert.Equal(expected, await content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Form_rejects_invalid_lengths_and_control_characters()
    {
        var key = new string('k', 128);
        var value = new string('v', 4096);
        using var valid = Body("form", key + "=" + value);
        foreach (var invalid in new[] { key + "x=1", "k=" + value + "x", "=1", "k=a\nb", "a\nb=c" })
            Assert.Throws<InvalidOperationException>(() => Body("form", invalid));
    }

    [Theory]
    [InlineData("image/png", "image/png")]
    [InlineData("image/bmp", "image/bmp")]
    [InlineData("image/gif", "image/gif")]
    [InlineData("IMAGE/JPEG; name=example", "image/jpeg")]
    [InlineData("image/png; invalid", "image/png")]
    [InlineData("image/png; =", "application/octet-stream")]
    [InlineData("image/png-extra", "application/octet-stream")]
    [InlineData("application/octet-stream", "application/octet-stream")]
    [InlineData("text/plain", "application/octet-stream")]
    public async Task Multipart_restricts_types_and_uses_safe_name_without_changing_bytes(string contentType, string expected)
    {
        var raw = JsonSerializer.Serialize(new
        {
            fields = (object?)null,
            files = new[] { new { fileName = "", contentType, base64Content = "AAH/" } }
        });
        using var content = Assert.IsType<MultipartFormDataContent>(Body("multipart", raw));
        var file = Assert.Single(content);
        Assert.Equal(expected, file.Headers.ContentType?.MediaType);
        Assert.Empty(file.Headers.ContentType!.Parameters);
        Assert.Equal("payload.bin", file.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal(new byte[] { 0, 1, 255 }, await file.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("folder/image.png", "image.png")]
    [InlineData(" ", "payload.bin")]
    public void Multipart_drops_directories_and_replaces_empty_or_oversized_names(string name, string expected)
    {
        foreach (var pair in new[] { (name, expected), (new string('x', 201), "payload.bin") })
        {
            var raw = JsonSerializer.Serialize(new { files = new[] { new { fileName = pair.Item1, base64Content = "AQ==" } } });
            using var content = Assert.IsType<MultipartFormDataContent>(Body("multipart", raw));
            Assert.Equal(pair.Item2, Assert.Single(content).Headers.ContentDisposition?.FileName?.Trim('"'));
        }
    }

    [Fact]
    public void Empty_binary_and_missing_multipart_inputs_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => _sut.BuildBinaryContent(ReadOnlyMemory<byte>.Empty));
        Assert.Throws<InvalidOperationException>(() => Body("binary", " "));
        Assert.Throws<InvalidOperationException>(() => Body("multipart", null));
        Assert.Throws<InvalidOperationException>(() => Body("multipart", """{"files":[{"base64Content":""}]}"""));
    }
}
