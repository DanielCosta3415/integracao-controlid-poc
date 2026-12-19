using System.Net;
using Integracao.ControlID.PoC.ViewModels.Monitor;
using Integracao.ControlID.PoC.ViewModels.System;
using Push = Integracao.ControlID.PoC.ViewModels.Push;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Theory]
    [InlineData(false, true, "Indefinido", "Indefinido")]
    [InlineData(true, true, "Sim", "Não")]
    [InlineData(true, false, "Não", "Sim")]
    public async Task Vpn_requires_confirmed_flags_before_saving(bool known, bool enabled, string vpn, string login)
    {
        var html = WebUtility.HtmlDecode(await RenderAsync("System/Vpn", new SystemVpnViewModel
        {
            ConfigurationRead = known,
            Enabled = enabled,
            LoginEnabled = !enabled
        }));
        Assert.Contains($"VPN habilitada</span><strong>{vpn}</strong>", html);
        Assert.Contains($"Login manual</span><strong>{login}</strong>", html);
        var save = Assert.Single(html.Split("<button "), part => part.StartsWith("type=\"submit\"") &&
            part.Contains(">Salvar configuração</button>"));
        Assert.Equal(!known, save.Split('>')[0].Contains("disabled"));
        Assert.Equal(!known, html.Contains("Configuração não confirmada"));
    }

    [Theory]
    [InlineData("Push", "push")]
    [InlineData("Webhook", "webhook")]
    public async Task Monitor_MissingCollectionShowsZeroEvents(string action, string channel)
    {
        object model = action == "Push"
            ? new MonitorPushListViewModel { Events = null! }
            : new MonitorWebhookListViewModel { Events = null! };
        var html = await RenderAsync("Monitor/" + action, model);
        Assert.Contains("0 eventos", html);
        Assert.Contains($"Nenhum evento {channel} recebido.", html);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PushDetails_DistinguishesRawAndParsedContent(bool raw)
    {
        var html = await RenderAsync("PushCenter/Details", new Push.PushEventViewModel
        {
            Payload = raw ? "" : "<parsed>",
            RawJson = raw ? "<raw>" : ""
        });
        Assert.Contains(raw ? "&lt;raw&gt;" : "&lt;parsed&gt;", html);
        Assert.Contains(raw ? "Sem payload disponível." : "Sem JSON bruto disponível.", WebUtility.HtmlDecode(html));
    }

    [Theory]
    [InlineData(null, "Indefinido", null)]
    [InlineData(false, "Não", "warning")]
    [InlineData(true, "Sim", "success")]
    public async Task Vpn_DistinguishesUnknownFileStateAndEscapesFeedback(bool? file, string label, string? tone)
    {
        var html = await RenderAsync("System/Vpn", new SystemVpnViewModel
        {
            HasFile = file,
            Enabled = file == true,
            LoginEnabled = file == false,
            ResultStatusType = tone ?? "",
            ResultMessage = "<result>",
            LastResponseJson = "<response>"
        }, (_, temp) =>
        {
            temp["StatusMessage"] = "<notice>";
            if (tone != null)
                temp["StatusType"] = tone;
        });
        Assert.Contains($"Arquivo presente</span><strong>{label}</strong>", WebUtility.HtmlDecode(html));
        Assert.Contains($"alert-{tone ?? "info"}\">&lt;notice&gt;", html);
        Assert.Contains("&lt;response&gt;", html);
        Assert.Contains("&lt;result&gt;", html);
    }
}
