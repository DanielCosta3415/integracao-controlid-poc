using System.Text.Json;
using Integracao.ControlID.PoC.Services.DocumentedFeatures;
using Integracao.ControlID.PoC.Services.OperationModes;
using Integracao.ControlID.PoC.ViewModels.DocumentedFeatures;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public sealed class DocumentedPayloadContractTests
{
    private readonly DocumentedFeaturesPayloadFactory _factory = new(new OperationModesPayloadFactory());

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AfdExport_OmitsUnsetFiltersAndPreservesLeapDay(bool nsr, bool date)
    {
        var payload = JsonSerializer.SerializeToElement(_factory.BuildAfdExport(new DocumentedFeaturesViewModel
        {
            AfdMode = "595",
            AfdInitialNsr = nsr ? 41 : null,
            AfdInitialDate = date ? new DateTime(2024, 2, 29, 23, 59, 59, DateTimeKind.Utc) : null
        }));

        Assert.Equal("595", payload.GetProperty("mode").GetString());
        Assert.Equal(nsr, payload.TryGetProperty("initial_nsr", out var sequence));
        if (nsr)
            Assert.Equal(41, sequence.GetInt32());
        Assert.Equal(date, payload.TryGetProperty("initial_date", out var start));
        if (date)
        {
            Assert.Equal(29, start.GetProperty("day").GetInt32());
            Assert.Equal(2, start.GetProperty("month").GetInt32());
            Assert.Equal(2024, start.GetProperty("year").GetInt32());
            Assert.Equal(3, start.EnumerateObject().Count());
        }
    }

    [Theory]
    [InlineData("config")]
    [InlineData("api")]
    [InlineData("usb")]
    [InlineData("network")]
    [InlineData("time")]
    [InlineData("online")]
    [InlineData("menu")]
    public void AuditExport_MapsOnlySelectedSourceToNumericOne(string selected)
    {
        var payload = JsonSerializer.SerializeToElement(_factory.BuildAuditLogsExport(new DocumentedFeaturesViewModel
        {
            AuditConfig = selected == "config",
            AuditApi = selected == "api",
            AuditUsb = selected == "usb",
            AuditNetwork = selected == "network",
            AuditTime = selected == "time",
            AuditOnline = selected == "online",
            AuditMenu = selected == "menu"
        }));
        Assert.Equal(7, payload.EnumerateObject().Count());
        foreach (var name in new[] { "config", "api", "usb", "network", "time", "online", "menu" })
            Assert.Equal(name == selected ? 1 : 0, payload.GetProperty(name).GetInt32());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void OnlineSettings_StandaloneDropsRemoteConfigurationAndUsesLocalIdentification(bool online, bool local)
    {
        var payload = JsonSerializer.SerializeToElement(_factory.BuildOnlineSettings(new DocumentedFeaturesViewModel
        {
            OnlineEnabled = online,
            OnlineLocalIdentification = local,
            OnlineExtractTemplate = !local,
            OnlineMaxRequestAttempts = 4
        }, 71));
        var general = payload.GetProperty("general");
        Assert.Equal(online ? "1" : "0", general.GetProperty("online").GetString());
        Assert.Equal(!online || local ? "1" : "0", general.GetProperty("local_identification").GetString());
        Assert.Equal(online, payload.TryGetProperty("online_client", out var client));
        if (online)
        {
            Assert.Equal("71", client.GetProperty("server_id").GetString());
            Assert.Equal("4", client.GetProperty("max_request_attempts").GetString());
            Assert.Equal(local ? "0" : "1", client.GetProperty("extract_template").GetString());
        }
    }
}
