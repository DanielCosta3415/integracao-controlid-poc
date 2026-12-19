using System.Net;
using Integracao.ControlID.PoC.ViewModels.Catra;
using Integracao.ControlID.PoC.ViewModels.DocumentedFeatures;
using Integracao.ControlID.PoC.ViewModels.OperationModes;
using Integracao.ControlID.PoC.ViewModels.Privacy;
using Integracao.ControlID.PoC.ViewModels.System;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    public async Task Privacy_OnlyUnambiguousReportsOfferExportAndMinimizedResults(bool? ambiguous, int count)
    {
        var model = new PrivacySubjectRequestViewModel
        {
            Report = ambiguous is null ? null : new PrivacySubjectReportViewModel
            {
                IsAmbiguous = ambiguous.Value,
                IdentifierRef = "subject-fixture",
                MatchedUserRefs = ["internal-fixture"],
                RightsCoverage = ["rights-fixture"],
                RequiredHumanDecisions = ["decision-fixture"],
                DataCategories = [new() { Area = "area-fixture", RecordCount = count }]
            }
        };
        var html = WebUtility.HtmlDecode(await RenderAsync("Privacy/Index", model));
        Assert.DoesNotContain("internal-fixture", html);
        var form = Assert.Single(html.Split("<form ").Skip(1)).Split("</form>")[0];
        Assert.Contains("method=\"post\"", form.Split('>')[0]);
        Assert.Contains("name=\"__RequestVerificationToken\"", form);
        Assert.DoesNotContain("formmethod=", form);
        Assert.Equal(ambiguous == false, form.Contains("formaction=\"/Privacy/Export\""));
        Assert.Equal(ambiguous == true, html.Contains("Refine a pesquisa pelo ID."));
        foreach (var marker in new[] { "Exportar JSON", "subject-fixture", "area-fixture", "decision-fixture", "rights-fixture" })
            Assert.Equal(ambiguous == false, html.Contains(marker));
        if (ambiguous == false)
            Assert.Contains(count > 0 ? "Dados localizados" : "Sem dados locais", html);
    }

    [Theory]
    [InlineData("attendance", "Attendance")]
    [InlineData("online", "OnlineMode")]
    [InlineData("security", "Security")]
    [InlineData("visitors", "Visitors")]
    [InlineData("idcloud", "IdCloud")]
    [InlineData("alarm", "Alarm")]
    public async Task DocumentedFeatures_ResponseIsEncodedAndScopedToOneSection(string section, string action)
    {
        var model = new DocumentedFeaturesViewModel
        {
            ActiveSection = section,
            ResponseJson = "<fixture>",
            AlarmActive = true,
            ResultMessage = "result-fixture",
            ResultStatusType = "success"
        };
        var html = await RenderAsync("DocumentedFeatures/Index", model);
        Assert.DoesNotContain("<fixture>", html);
        var parts = html.Split("&lt;fixture&gt;");
        Assert.Equal(2, parts.Length);
        var card = parts[0].Split("class=\"card-body\"").Last();
        Assert.Contains($"action=\"/DocumentedFeatures/{action}\"", card);
        Assert.Contains("result-fixture", html);
        model.ResponseJson = " ";
        model.ResultMessage = "";
        model.ErrorMessage = "<error-fixture>";
        html = await RenderAsync("DocumentedFeatures/Index", model);
        Assert.Contains("&lt;error-fixture&gt;", html);
        Assert.DoesNotContain("<pre class=\"small mb-0\">", html);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("information")]
    [InlineData("file-status")]
    [InlineData("response")]
    public async Task Vpn_IsolatesEachTechnicalResponse(string panel)
    {
        var payload = $"{{\"source\":\"{panel}\"}}";
        var html = WebUtility.HtmlDecode(await RenderAsync("System/Vpn", new SystemVpnViewModel
        {
            StatusJson = panel == "status" ? payload : "",
            InformationJson = panel == "information" ? payload : "",
            FileStatusJson = panel == "file-status" ? payload : "",
            LastResponseJson = panel == "response" ? payload : ""
        }));
        var response = Assert.Single(html.Split("<pre ").Skip(1)).Split("</pre>")[0];
        Assert.Contains($"id=\"system-vpn-{panel}\"", response);
        Assert.EndsWith(">" + payload, response);
    }

    [Theory]
    [InlineData(0, "Entrada", "allow", "clockwise", 1)]
    [InlineData(1, "Saída", "relay", "anticlockwise", 2)]
    [InlineData(9, "9", "collector", "both", 1)]
    public async Task Catra_ListAndDetailAgreeOnDirectionAndMissingTime(
        int direction, string label, string action, string rotation, int relay)
    {
        DateTime? time = direction == 9 ? null : new DateTime(2025, 11, 12, 13, 14, 0);
        var item = new CatraEventViewModel
        {
            Direction = direction,
            Time = time,
            CreatedAt = time,
            Info = "<turn-fixture>"
        };
        var list = await RenderAsync("Catra/Index", new CatraEventListViewModel
        {
            CatraEvents = [item],
            OpenCommand = new() { ActionType = action, AllowDirection = rotation, Relay = relay },
            LeftTurns = direction == 0 ? 1 : null,
            RightTurns = direction == 1 ? 1 : null,
            ExitTurns = direction == 9 ? 0 : null
        });
        foreach (var value in new[] { action, rotation, relay.ToString() })
            Assert.Contains($"value=\"{value}\" selected=\"selected\"", list);
        foreach (var html in new[] { list, await RenderAsync("Catra/Details", item) })
        {
            Assert.Contains($">{label}<", WebUtility.HtmlDecode(html));
            Assert.Contains(time.HasValue ? ">12/11/2025 13:14<" : ">-<", html);
            Assert.Contains("&lt;turn-fixture&gt;", html);
        }
    }

    [Theory]
    [InlineData(null, "Indefinido")]
    [InlineData(false, "Não")]
    [InlineData(true, "Sim")]
    public async Task Vpn_DistinguishesUnknownFromAbsentAndOnlyShowsAvailablePayloads(bool? present, string expected)
    {
        var payload = present.HasValue ? "{\"fixture\":true}" : " ";
        var html = WebUtility.HtmlDecode(await RenderAsync("System/Vpn", new SystemVpnViewModel
        {
            Enabled = present == true,
            LoginEnabled = present == false,
            HasFile = present,
            StatusCode = present.HasValue ? 42 : null,
            StatusDescription = "fixture-status",
            StatusJson = payload,
            FileStatusJson = payload,
            InformationJson = payload,
            LastResponseJson = payload,
            ErrorMessage = present is null ? "unknown-fixture" : "",
            ResultMessage = present.HasValue ? "response-fixture" : "",
            ResultStatusType = present == true ? "success" : ""
        }));
        Assert.Contains($"Arquivo presente</span><strong>{expected}</strong>", html);
        Assert.Equal(present.HasValue, html.Contains("fixture-status (42)"));
        Assert.Contains(present.HasValue ? "response-fixture" : "unknown-fixture", html);
        foreach (var panel in new[] { "information", "status", "file-status", "response" })
            Assert.Equal(present.HasValue, html.Contains($"system-vpn-{panel}"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OperationModes_AnnouncesReconciliationAndDistinguishesCurrentProfile(bool current)
    {
        var html = await RenderAsync("OperationModes/Index", new OperationModesViewModel
        {
            SessionValidated = current,
            CurrentServerId = 42,
            ReuseExistingDevice = current,
            DetectedProductModel = "model-fixture",
            DetectedSerialNumber = "serial-fixture",
            ReconciliationMessage = "reconcile-fixture",
            ResultMessage = "result-fixture",
            ResultStatusType = current ? "success" : "",
            ResponseJson = "{\"fixture\":true}",
            Profiles = [new() { Label = "profile-fixture", IsCurrent = current }],
            RecentSignals = [new() { Label = "<signal-fixture>", Description = "signal-description" }]
        });
        Assert.Contains("role=\"alert\">reconcile-fixture", html);
        Assert.Contains("role=\"status\" aria-live=\"polite\"", html);
        Assert.Contains("operation-modes-response-json", html);
        Assert.Contains("apenas o indicador de validade é exibido", WebUtility.HtmlDecode(html));
        Assert.Equal(current, html.Contains("operation-mode-card--current"));
        Assert.Contains("role=\"listitem\"", html);
        Assert.Contains("&lt;signal-fixture&gt;", html);
        Assert.Contains(current ? "<strong>Válida</strong>" : "<strong>Pendente</strong>", WebUtility.HtmlDecode(html));
    }
}
