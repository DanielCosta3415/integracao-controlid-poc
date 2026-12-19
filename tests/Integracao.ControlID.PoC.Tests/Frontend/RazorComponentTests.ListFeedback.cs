using System.Net;
using Integracao.ControlID.PoC.ViewModels.AccessLogs;
using Integracao.ControlID.PoC.ViewModels.AccessRules;
using Integracao.ControlID.PoC.ViewModels.Catra;
using Integracao.ControlID.PoC.ViewModels.ChangeLogs;
using Integracao.ControlID.PoC.ViewModels.Errors;
using Integracao.ControlID.PoC.ViewModels.Logo;
using Integracao.ControlID.PoC.ViewModels.OfficialApi;
using Integracao.ControlID.PoC.ViewModels.OperationModes;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Theory]
    [InlineData("AccessLogs", "Nenhum registro de acesso encontrado com os filtros atuais.")]
    [InlineData("AccessRules", "Nenhuma regra de acesso encontrada nesta página.")]
    [InlineData("Catra", "Nenhum evento de catraca encontrado.")]
    [InlineData("ChangeLogs", "Nenhum log de alteração encontrado.")]
    [InlineData("Errors", "Nenhum erro registrado.")]
    [InlineData("Logo", "Nenhum logo encontrado.")]
    public async Task Empty_lists_distinguish_load_failure_from_no_results(string controller, string emptyText)
    {
        object Model(string error) => controller switch
        {
            "AccessLogs" => new AccessLogListViewModel { ErrorMessage = error },
            "AccessRules" => new AccessRuleListViewModel { ErrorMessage = error },
            "Catra" => new CatraEventListViewModel { ErrorMessage = error },
            "ChangeLogs" => new ChangeLogListViewModel { ErrorMessage = error },
            "Errors" => new ErrorListViewModel { ErrorMessage = error },
            "Logo" => new LogoListViewModel { ErrorMessage = error },
            _ => throw new ArgumentOutOfRangeException(nameof(controller))
        };

        var path = $"{controller}/Index";
        var empty = await RenderAsync(path, Model(string.Empty));
        Assert.Contains(emptyText, WebUtility.HtmlDecode(empty));
        Assert.DoesNotContain("alert-danger", empty);

        var failed = await RenderAsync(path, Model("Falha <fixture>"));
        Assert.DoesNotContain(emptyText, WebUtility.HtmlDecode(failed));
        var role = controller is "Logo" or "AccessRules" ? " role=\"alert\"" : string.Empty;
        Assert.Contains($"<div class=\"alert alert-danger\"{role}>Falha &lt;fixture&gt;</div>", failed);
        Assert.DoesNotContain("<fixture>", failed);
    }

    [Fact]
    public async Task Operation_modes_error_is_announced_and_preserves_attempted_server_name()
    {
        var model = new OperationModesViewModel { ErrorMessage = "Falha <fixture>", ServerName = "original" };
        var html = await RenderAsync("OperationModes/Index", model, configure: (data, _) =>
            data.ModelState.SetModelValue(nameof(model.ServerName), "fixture-server", "fixture-server"));

        Assert.Contains("role=\"alert\">Falha &lt;fixture&gt;</div>", html);
        Assert.Contains("value=\"fixture-server\"", html);
        Assert.DoesNotContain("value=\"original\"", html);
    }

    [Fact]
    public async Task Official_catalog_shows_query_metadata_and_documentation_but_no_invocation_for_anonymous_viewer()
    {
        var model = new OfficialApiIndexViewModel
        {
            Endpoints =
            [
                new()
                {
                    Id = "fixture-query",
                    Category = "Fixture",
                    Title = "Consulta",
                    Path = "/fixture.fcgi",
                    BodyKind = " Query ",
                    Invokable = true,
                    DocumentationUrl = "https://example.invalid/fixture"
                }
            ]
        };

        var html = await RenderAsync("OfficialApi/Index", model);
        var decoded = WebUtility.HtmlDecode(html);
        Assert.Contains("Parâmetros de consulta", decoded);
        Assert.Contains("Invocação e detalhes técnicos restritos a administradores.", decoded);
        Assert.Contains("href=\"https://example.invalid/fixture\"", html);
        Assert.DoesNotContain("data-endpoint-id=", html);
        Assert.DoesNotContain("Abrir invocação", decoded);
    }
}
