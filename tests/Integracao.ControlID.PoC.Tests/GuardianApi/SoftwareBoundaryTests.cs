using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Navigation;
using Integracao.ControlID.PoC.Services.ProductSpecific;
using Integracao.ControlID.PoC.Services.Push;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class SoftwareBoundaryTests
{
    [Theory]
    [InlineData("invalid", "lab")]
    [InlineData("192.0.2.1", " ")]
    [InlineData("192.0.2.1", null)]
    public void Incomplete_push_origin_cannot_be_repaired_by_a_query_claim(string ip, string? device)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        context.Request.QueryString = new QueryString("?device_id=lab");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Push:Origins:0:RemoteIp"] = ip,
            ["Push:Origins:0:DeviceId"] = device
        }).Build();
        Assert.Null(PushIngressOrigin.Resolve(context.Request, config));
    }

    [Fact]
    public async Task Blank_targets_share_one_concurrency_budget_without_blocking_known_devices()
    {
        using var limiter = new OfficialApiConcurrencyLimiter(new OptionsWrapper<ControlIdConcurrencyOptions>(
            new() { MaxConcurrentRequestsPerDevice = 1, QueueLimitPerDevice = 0 }));
        using (await limiter.AcquireAsync("", CancellationToken.None))
        {
            await Assert.ThrowsAsync<OfficialApiConcurrencyRejectedException>(async () =>
            {
                using var unexpected = await limiter.AcquireAsync("  ", CancellationToken.None);
            });
            using var other = await limiter.AcquireAsync("lab", CancellationToken.None);
        }
        using var recovered = await limiter.AcquireAsync(" ", CancellationToken.None);
    }

    [Fact]
    public async Task Invalid_media_type_and_invalid_fallback_use_binary_for_both_download_paths()
    {
        var buffered = new OfficialApiBinaryFileResultFactory().Create(
            new OfficialApiInvocationResult { ResponseContentType = "invalid", ResponseBody = "abc" },
            "file.bin", "invalid");
        var response = new DefaultHttpContext().Response;
        await OfficialApiDownloadResponse.ApplyAsync(response, new OfficialApiStreamMetadata(200, "invalid", 3),
            "file.bin", "invalid");

        Assert.Equal("application/octet-stream", buffered.ContentType);
        Assert.Equal(buffered.ContentType, response.ContentType);
        Assert.Equal("abc"u8.ToArray(), buffered.FileContents);
        Assert.Equal(3L, response.ContentLength);
    }

    [Fact]
    public void Missing_navigation_context_does_not_select_an_unrelated_module()
    {
        var catalog = new NavigationCatalogService();
        Assert.Null(catalog.GetDomain(null));
        Assert.Null(catalog.GetDomainByController(null));
        Assert.Null(catalog.GetModule(null, "Index"));
        Assert.Equal("Operação", NavigationPresentationHelper.GetExperienceLabel(null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Absent_sensitive_values_do_not_create_encrypted_records(string? value)
    {
        var protector = new SensitiveDataProtector(new EphemeralDataProtectionProvider());
        Assert.Empty(protector.Protect(value, "test"));
        Assert.Empty(protector.Unprotect(value, "test"));
    }

    [Theory]
    [InlineData("2147483648")]
    [InlineData("not-a-number")]
    [InlineData("1.5")]
    public void Invalid_integer_config_preserves_fallback_in_root_and_nested_sections(string input)
    {
        var reader = new ProductSpecificJsonReader();
        var root = JsonSerializer.SerializeToElement(new { count = input, device = new { count = input } });
        Assert.Equal(17, reader.GetConfigInt(root, "device", "count", 17));
        Assert.Equal(17, reader.GetRootInt(root, "count", 17));
        Assert.False(reader.GetRootBool(root, "count"));
        Assert.Equal(17, reader.GetRootInt(root, "device", 17));
    }
}
