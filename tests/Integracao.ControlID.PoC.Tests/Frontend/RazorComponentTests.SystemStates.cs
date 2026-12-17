using System.Net;
using Integracao.ControlID.PoC.Services.ProductSpecific;
using Integracao.ControlID.PoC.ViewModels.OfficialApi;
using Integracao.ControlID.PoC.ViewModels.OfficialObjects;
using Integracao.ControlID.PoC.ViewModels.ProductSpecific;
using Integracao.ControlID.PoC.ViewModels.System;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Theory]
    [InlineData(true, "success", "Habilitado", "success", "success")]
    [InlineData(false, " ", "Desabilitado", "info", "neutral")]
    public async Task NetworkReflectsSslAndSeparatesAlertAndPanelDefaults(
        bool ssl, string status, string label, string alert, string badge)
    {
        var html = await RenderAsync("System/Network", new SystemNetworkViewModel
        {
            SslEnabled = ssl,
            ResultMessage = "fixture-network",
            ResultStatusType = status,
            LastResponseJson = "{\"host\":\"<fixture-host>\"}"
        });

        Assert.Contains($"<span>SSL</span><strong>{label}</strong>", html);
        Assert.Contains($"class=\"alert alert-{alert}\"", html);
        Assert.Contains("fixture-network", html);
        Assert.Contains($"app-chip--{badge}", html);
        Assert.Contains("data-copy-target=\"system-network-response\"", html);
        Assert.Contains("&lt;fixture-host&gt;", html);
        Assert.DoesNotContain("<fixture-host>", html);
    }

    [Fact]
    public async Task NetworkFailureKeepsConfirmationAndUploadWithoutResponsePanel()
    {
        var html = await RenderAsync("System/Network", new SystemNetworkViewModel
        {
            ErrorMessage = "fixture-offline"
        });

        Assert.Contains("alert-danger\">fixture-offline", html);
        Assert.Contains("placeholder=\"Digite ALTERAR REDE\"", html);
        Assert.Contains("enctype=\"multipart/form-data\"", html);
        Assert.DoesNotContain("system-network-response", html);
    }

    [Fact]
    public async Task MissingSystemInfoHidesDeviceActionsAndRawResponse()
    {
        var html = await RenderAsync("System/Info", new SystemInfoViewModel
        {
            ErrorMessage = "fixture-unavailable"
        });

        Assert.Contains("alert-danger\">fixture-unavailable", html);
        Assert.Contains("Não foi possível obter as informações do sistema.", html);
        Assert.DoesNotContain("name=\"confirmationPhrase\"", html);
        Assert.DoesNotContain("system-info-raw", html);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("{\"fixture\":42}")]
    public async Task SystemInfoOffersBothResetModesIndependentlyOfRawData(string raw)
    {
        var html = await RenderAsync("System/Info", new SystemInfoViewModel
        {
            SystemInfo = new SystemInfoDto { Serial = "fixture-serial", RawJson = raw }
        });

        Assert.Contains("<strong>fixture-serial</strong>", html);
        var forms = html.Split("<form ").Skip(1).Select(part => part.Split("</form>")[0])
            .Where(form => form.Split('>')[0].Contains("action=\"/System/FactoryReset\"")).ToArray();
        Assert.Equal(2, forms.Length);
        foreach (var (label, keep) in new[] { ("Reset com rede", "true"), ("Reset total", "false") })
        {
            var form = Assert.Single(forms, item => item.Contains($">{label}</button>"));
            Assert.Contains("method=\"post\"", form.Split('>')[0]);
            Assert.Contains("name=\"__RequestVerificationToken\"", form);
            Assert.Contains($"name=\"keepNetworkInfo\" value=\"{keep}\"", form);
            Assert.Contains("placeholder=\"Digite RESET FABRICA\"", form);
        }
        if (string.IsNullOrWhiteSpace(raw))
        {
            Assert.DoesNotContain("system-info-raw", html);
        }
        else
        {
            Assert.Contains("id=\"system-info-raw\"", html);
            Assert.Contains(raw, WebUtility.HtmlDecode(html));
        }
    }

    [Fact]
    public async Task HashResultRequiresHashAndIncludesSaltOnlyWhenPresent()
    {
        var model = new HashPasswordViewModel { Salt = "fixture-salt" };
        var empty = await RenderAsync("System/HashPassword", model);
        Assert.Contains("type=\"password\"", empty);
        Assert.DoesNotContain("system-hash-password-result", empty);
        Assert.DoesNotContain(model.Salt, empty);

        model.Hash = "fixture-digest";
        var salted = WebUtility.HtmlDecode(await RenderAsync("System/HashPassword", model));
        Assert.Contains("id=\"system-hash-password-result\"", salted);
        Assert.Contains("Hash:\nfixture-digest\n\nSalt:\nfixture-salt", salted);

        model.Salt = " ";
        var plain = await RenderAsync("System/HashPassword", model);
        Assert.Contains(">fixture-digest</pre>", plain);
        Assert.DoesNotContain("Salt associado:", plain);
    }

    [Fact]
    public async Task ProductSpecificShowsActiveCallAudioInventoryAndSipResponse()
    {
        var html = WebUtility.HtmlDecode(await RenderAsync("ProductSpecific/Index", new ProductSpecificViewModel
        {
            ActiveSection = ProductSpecificSections.Sip,
            SipStatusCode = 200,
            SipInCall = true,
            SipAudioExists = true,
            AccessAudioHasAuthorized = true,
            AccessAudioHasUseMask = true,
            ResultMessage = "fixture-call",
            ResultStatusType = "success",
            ResponseJson = "{\"status\":200}"
        }));

        Assert.Contains("alert-success\" role=\"status\" aria-live=\"polite\"", html);
        Assert.Contains("fixture-call", html);
        Assert.Contains("Status 200 | Em chamada: Sim", html);
        Assert.Contains("Arquivo personalizado: Sim", html);
        Assert.Contains("<strong>2/4</strong>", html);
        Assert.Contains("<strong>Autorizado:</strong> Sim", html);
        Assert.Contains("<strong>Não autorizado:</strong> Não", html);
        Assert.Contains("Resposta do intercom SIP", html);
        Assert.Contains("{\"status\":200}", html);
    }

    [Fact]
    public async Task ProductSpecificUnavailableSipStillReportsConfiguredAccessAudio()
    {
        var html = WebUtility.HtmlDecode(await RenderAsync("ProductSpecific/Index", new ProductSpecificViewModel
        {
            ErrorMessage = "fixture-sip-offline",
            AccessAudioHasNotIdentified = true,
            AccessAudioHasNotAuthorized = true
        }));

        Assert.Contains("role=\"alert\">fixture-sip-offline", html);
        Assert.Contains("<strong>Status SIP:</strong> Indisponível", html);
        Assert.Contains("<strong>Em chamada:</strong> Não", html);
        Assert.Contains("<strong>Não identificado:</strong> Sim", html);
        Assert.Contains("<strong>Não autorizado:</strong> Sim", html);
        Assert.DoesNotContain("product-specific-response-json", html);
    }

    [Fact]
    public async Task EndpointContractRendersQueryAndClampsBodyIndentation()
    {
        var html = await RenderAsync("Shared/_EndpointContractPanel", new OfficialApiContractViewModel
        {
            QueryTemplate = "limit=2&offset=1",
            QueryParameters = [new() { Path = "limit", Example = "2", SourceLabel = "fixture-query" }],
            BodyParameters =
            [
                new() { Path = "root", Depth = -1 },
                new() { Path = "root.child", Depth = 9, RequirementLabel = "fixture-required" }
            ],
            SamplePayload = "{\"root\":\"<fixture-value>\"}",
            DeveloperTips = ["fixture-tip"]
        });

        Assert.Contains("<code>limit=2&amp;offset=1</code>", html);
        Assert.Contains("<td><code>limit</code></td>", html);
        Assert.Contains("<td>fixture-query</td>", html);
        Assert.Contains("depth-0\"><code>root</code>", html);
        Assert.Contains("depth-6\"><code>root.child</code>", html);
        Assert.Contains("<td>fixture-required</td>", html);
        Assert.Contains("&lt;fixture-value&gt;", html);
        Assert.Contains("app-note\">fixture-tip", html);
        Assert.DoesNotContain("app-empty", html);
    }

    [Theory]
    [InlineData("")]
    [InlineData("fixture-guidance")]
    public async Task EndpointContractWithoutFieldsOmitsTablesAndOptionalExamples(string guidance)
    {
        var html = await RenderAsync("Shared/_EndpointContractPanel", new OfficialApiContractViewModel
        {
            QueryGuidance = guidance
        });

        Assert.Contains("Este endpoint não expõe corpo estruturado", html);
        Assert.DoesNotContain("<table", html);
        Assert.DoesNotContain("Payload de exemplo", html);
        Assert.DoesNotContain("Pontos de atenção", html);
        if (guidance.Length == 0)
        {
            Assert.DoesNotContain("Query adicional", html);
        }
        else
        {
            Assert.Contains("<p>fixture-guidance</p>", html);
        }
    }

    [Theory]
    [InlineData("", "Este modulo", "", "info")]
    [InlineData("fixture-screen", "fixture-screen", "success", "success")]
    public async Task OfficialObjectsBindsGuidanceAndDestroyPromptToSelection(
        string screen, string destination, string status, string alert)
    {
        var html = await RenderAsync("OfficialObjects/Index", new OfficialObjectsViewModel
        {
            SelectedObjectName = "zones",
            Definitions =
            [
                new("areas", "other-summary", "id", "{}", "{}", "{}", "{}", "other-screen"),
                new("zones", "fixture-summary", "zone_id", "{}", "{}", "{}", "{}", screen)
            ],
            ResultMessage = "fixture-loaded",
            ResultStatusType = status,
            ResponseJson = "{\"zones\":[\"<fixture-zone>\"]}"
        });

        Assert.Contains("<strong>Resumo:</strong> fixture-summary", html);
        Assert.Contains("<strong>Chaves usuais:</strong> zone_id", html);
        Assert.Contains($"<td>{destination}</td>", html);
        if (screen.Length == 0)
        {
            Assert.DoesNotContain("Tela dedicada existente:", html);
        }
        else
        {
            Assert.Contains("Tela dedicada existente:</strong> fixture-screen", html);
        }
        Assert.Contains("placeholder=\"Digite DESTROY zones\"", html);
        Assert.DoesNotContain("DESTROY areas", html);
        Assert.Contains($"alert-{alert}\">fixture-loaded", html);
        Assert.Contains("&lt;fixture-zone&gt;", html);
    }

    [Fact]
    public async Task UnknownOfficialObjectDoesNotBorrowAnotherDefinitionsGuidance()
    {
        var html = await RenderAsync("OfficialObjects/Index", new OfficialObjectsViewModel
        {
            SelectedObjectName = "unknown",
            Definitions = [new("areas", "fixture-area", "id", "{}", "{}", "{}", "{}", "fixture-screen")],
            ErrorMessage = "fixture-unknown"
        });

        Assert.Contains("alert-danger\">fixture-unknown", html);
        Assert.DoesNotContain("<strong>Resumo:</strong>", html);
        Assert.DoesNotContain("class=\"table-primary\"", html);
        Assert.DoesNotContain("<pre class=\"small mb-0\">", html);
    }
}
