using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Auth;
using Integracao.ControlID.PoC.ViewModels.Config;
using Integracao.ControlID.PoC.ViewModels.Hardware;
using Integracao.ControlID.PoC.ViewModels.Media;
using Integracao.ControlID.PoC.ViewModels.RemoteActions;
using Integracao.ControlID.PoC.ViewModels.System;
using Microsoft.AspNetCore.Http;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeviceLogin_ShowsSessionSelectionWithoutRepopulatingPassword(bool selected)
    {
        var session = new TestSession();
        const string address = "https://fixture.invalid";
        if (selected)
        {
            session.SetString("ControlID_DeviceAddress", address);
            session.SetString("ControlID_DeviceName", "<selected>");
        }
        var model = new LoginViewModel { Password = Guid.NewGuid().ToString("N") };
        var html = await RenderAsync("Auth/Login", model, session: session);
        Assert.Contains(selected ? "Equipamento pronto" : "Sem equipamento", html);
        Assert.Contains(selected ? "&lt;selected&gt;" : "Nenhum dispositivo selecionado", html);
        Assert.Equal(selected, html.Contains(address));
        Assert.DoesNotContain("<selected>", html);
        Assert.DoesNotContain(model.Password, html);
        var form = Assert.Single(html.Split("<form ").Skip(1)).Split("</form>")[0];
        Assert.Contains("method=\"post\"", form.Split('>')[0]);
        Assert.Contains("name=\"Password\"", form);
        Assert.Contains("name=\"__RequestVerificationToken\"", form);
    }

    [Theory]
    [InlineData("Media/Index")]
    [InlineData("Config/Index")]
    [InlineData("RemoteActions/Index")]
    [InlineData("System/Info")]
    [InlineData("System/Vpn")]
    [InlineData("Hardware/Status")]
    public async Task TemporaryFeedback_EncodesMessagesAndDefaultsToInfo(string path)
    {
        object model = path switch
        {
            "Media/Index" => new PhotoListViewModel(),
            "Config/Index" => new ConfigListViewModel(),
            "RemoteActions/Index" => new RemoteActionListViewModel(),
            "System/Info" => new SystemInfoViewModel(),
            "System/Vpn" => new SystemVpnViewModel(),
            "Hardware/Status" => new HardwareStatusViewModel(),
            _ => throw new ArgumentOutOfRangeException(nameof(path))
        };
        foreach (var tone in new[] { "warning", null })
        {
            var html = await RenderAsync(path, model, (data, temp) =>
            {
                temp["StatusMessage"] = "<feedback>";
                if (tone != null)
                    temp["StatusType"] = tone;
                if (path == "RemoteActions/Index")
                    data["ExecutionResult"] = "<execution>";
            });
            Assert.Contains($"class=\"alert alert-{tone ?? "info"}\">&lt;feedback&gt;</div>", html);
            Assert.DoesNotContain("<feedback>", html);
            if (path == "RemoteActions/Index")
                Assert.Contains(">&lt;execution&gt;</div>", html);
        }
    }

    [Fact]
    public async Task SharedStatus_AnnouncesEncodedContentAndOmitsEmptyAlerts()
    {
        var empty = await RenderAsync("Shared/_StatusMessage", " \t ");
        Assert.True(string.IsNullOrWhiteSpace(empty));
        var html = await RenderAsync("Shared/_StatusMessage", "<message>");
        Assert.Contains("role=\"status\"", html);
        Assert.Contains("aria-live=\"polite\"", html);
        Assert.Contains("aria-label=\"Fechar alerta\"", html);
        Assert.Contains("&lt;message&gt;", html);
        Assert.DoesNotContain("<message>", html);
    }
}
