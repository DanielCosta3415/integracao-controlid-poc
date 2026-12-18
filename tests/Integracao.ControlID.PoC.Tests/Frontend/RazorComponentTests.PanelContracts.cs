using System.Net;
using System.Xml.Linq;
using Integracao.ControlID.PoC.ViewModels.AccessRules;
using Integracao.ControlID.PoC.ViewModels.Config;
using Integracao.ControlID.PoC.ViewModels.Monitor;
using Integracao.ControlID.PoC.ViewModels.OfficialApi;
using Integracao.ControlID.PoC.ViewModels.Shared;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Theory]
    [InlineData("tcp")]
    [InlineData("ping")]
    [InlineData("nslookup")]
    public async Task Diagnostics_ShowsOnlyTheCompletedProbe(string probe)
    {
        var model = new ConfigDiagnosticsViewModel
        {
            ConnectionResultJson = probe == "tcp" ? "<tcp>" : "",
            PingResultJson = probe == "ping" ? "<ping>" : "",
            NslookupResultJson = probe == "nslookup" ? "<nslookup>" : ""
        };
        var html = await RenderAsync("Config/Diagnostics", model);
        foreach (var key in new[] { "tcp", "ping", "nslookup" })
            Assert.Equal(probe == key, html.Contains($"id=\"config-diagnostics-{key}\""));
        Assert.Contains($"&lt;{probe}&gt;", html);
    }

    [Fact]
    public async Task UnnamedPanels_GenerateDistinctIdsBoundToSummaryAndCopyButton()
    {
        async Task<string> RenderId()
        {
            var html = await RenderAsync("Shared/_RawResponsePanel", new RawResponsePanelViewModel
            {
                PanelId = "",
                Content = "<fixture>"
            });
            var start = html.IndexOf("<pre ", StringComparison.Ordinal);
            var end = html.IndexOf("</pre>", StringComparison.Ordinal);
            Assert.True(start >= 0 && end > start);
            var id = (string?)XElement.Parse(html[start..(end + 6)]).Attribute("id");
            Assert.NotNull(id);
            Assert.StartsWith("raw-panel-", id);
            Assert.Contains($"aria-controls=\"{id}\"", html);
            Assert.Contains($"data-copy-target=\"{id}\"", html);
            Assert.Contains($"id=\"{id}-summary\"", html);
            Assert.Contains($"aria-labelledby=\"{id}-summary\"", html);
            Assert.Contains("&lt;fixture&gt;", html);
            return id;
        }

        Assert.NotEqual(await RenderId(), await RenderId());
    }

    [Theory]
    [InlineData("PushDetails", true)]
    [InlineData("PushDetails", false)]
    [InlineData("WebhookDetails", true)]
    [InlineData("WebhookDetails", false)]
    public async Task MonitorDetails_IndependentlyHandlesMissingPayloadAndJson(string action, bool hasPayload)
    {
        var payload = hasPayload ? "<parsed>" : " ";
        var json = hasPayload ? "" : "<raw>";
        object model = action == "PushDetails"
            ? new PushEventViewModel { Payload = payload, RawJson = json }
            : new WebhookEventViewModel { Payload = payload, RawJson = json };
        var html = await RenderAsync("Monitor/" + action, model);
        Assert.Contains(hasPayload ? "&lt;parsed&gt;" : "&lt;raw&gt;", html);
        Assert.Contains(hasPayload ? "Sem JSON disponível." : "Sem payload disponível.", WebUtility.HtmlDecode(html));
    }

    [Theory]
    [InlineData(null, "Corpo não informado")]
    [InlineData("  ", "Corpo não informado")]
    [InlineData("<custom>", "<custom>")]
    public async Task AnonymousCatalog_HandlesUnknownFormatsWithoutOfferingInvocation(string? kind, string expected)
    {
        var html = await RenderAsync("OfficialApi/Index", new OfficialApiIndexViewModel
        {
            Endpoints = [new() { Id = "fixture", Category = "Fixture", BodyKind = kind!, ContentType = "" }]
        });
        var decoded = WebUtility.HtmlDecode(html);
        Assert.Contains(expected, decoded);
        Assert.Contains("Conteúdo não informado", decoded);
        Assert.DoesNotContain("<custom>", html);
        Assert.DoesNotContain("data-endpoint-id=\"fixture\"", html);
    }

    [Theory]
    [InlineData(null, "", "Novo", "Não definido")]
    [InlineData(52L, "fixture", "52", "fixture")]
    public async Task RuleEditor_UsesFallbackOnlyForMissingIdentity(long? id, string name, string expectedId, string expectedName)
    {
        var html = WebUtility.HtmlDecode(await RenderAsync("AccessRules/Edit", new AccessRuleEditViewModel
        {
            Id = id,
            Name = name
        }));
        Assert.Contains($"ID</span><strong>{expectedId}</strong>", html);
        Assert.Contains($"Nome</span><strong>{expectedName}</strong>", html);
    }

    [Fact]
    public async Task SessionList_MissingModelRendersEmptyState()
    {
        var html = await RenderAsync("Session/Index", null!);
        Assert.Contains("Nenhuma sessão ativa encontrada.", WebUtility.HtmlDecode(html));
    }
}
