using System.Net;
using Integracao.ControlID.PoC.Services.Navigation;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.AccessLogs;
using Integracao.ControlID.PoC.ViewModels.AccessRules;
using Integracao.ControlID.PoC.ViewModels.Cards;
using Integracao.ControlID.PoC.ViewModels.DocumentedFeatures;
using Integracao.ControlID.PoC.ViewModels.Errors;
using Integracao.ControlID.PoC.ViewModels.Groups;
using Integracao.ControlID.PoC.ViewModels.Monitor;
using Integracao.ControlID.PoC.ViewModels.ProductSpecific;
using Integracao.ControlID.PoC.ViewModels.Push;
using PushEventViewModel = Integracao.ControlID.PoC.ViewModels.Push.PushEventViewModel;
using Integracao.ControlID.PoC.ViewModels.Session;
using Integracao.ControlID.PoC.ViewModels.Shared;
using Integracao.ControlID.PoC.ViewModels.Workspace;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Theory]
    [InlineData("simulated", "Simulado", "Simulador local", "simulador local")]
    [InlineData("physical-unverified", "Físico/não confirmado", "Físico/não confirmado", "equipamento físico não confirmado")]
    public async Task Shell_and_connection_panel_agree_on_device_origin(
        string origin, string badge, string panel, string accessibleName)
    {
        var session = new TestSession();
        session.SetString("ControlID_DeviceAddress", "https://fixture.invalid");
        session.SetString("ControlID_ConnectionOrigin", origin);
        var html = WebUtility.HtmlDecode(await RenderAsync("Home/About", new object(), session: session, includeLayout: true));
        var originLabel = $"aria-label=\"Origem da conexão: {accessibleName}\"";
        Assert.Contains(originLabel, html);
        Assert.Equal(badge, html.Split(originLabel)[1].Split('>')[1].Split('<')[0].Trim());
        Assert.Contains($"<strong>{panel}</strong>", html);
    }

    [Theory]
    [InlineData("Shared/_TopNavigation")]
    [InlineData("Shared/_NavBar")]
    public async Task Navigation_without_matching_routes_keeps_module_links_inert(string view)
    {
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IUrlHelperFactory, MissingRoutes>()));
        var html = await RenderAsync(view, new PageShellContextViewModel(), hostServices: host.Services);
        var links = html.Split("<a ").Skip(1).Select(part => part.Split('>')[0])
            .Where(tag => tag.Contains("data-module-link")).ToArray();
        Assert.NotEmpty(links);
        Assert.All(links, link => Assert.Contains("href=\"#\"", link));
    }

    private sealed class MissingRoutes : IUrlHelperFactory
    {
        public IUrlHelper GetUrlHelper(ActionContext context) => new NoActionUrl(context);

        private sealed class NoActionUrl(ActionContext context) : UrlHelper(context)
        {
            public override string? Action(UrlActionContext context) => null;
        }
    }

    [Fact]
    public async Task Workspace_marks_only_the_selected_domain()
    {
        var domains = new NavigationCatalogService().GetDomains().Take(2).ToArray();
        var html = await RenderAsync("Workspace/Index", new WorkspaceExplorerViewModel
        {
            Domains = domains,
            SelectedDomainId = domains[1].Id
        });
        var cards = html.Split("<article ").Skip(1).Select(part => part.Split("</article>")[0]);
        var selected = Assert.Single(cards, card => card.Contains("is-selected"));
        Assert.Contains(domains[1].Title, WebUtility.HtmlDecode(selected));
    }

    [Theory]
    [InlineData("Groups/Create")]
    [InlineData("Groups/Edit")]
    [InlineData("AccessRules/Create")]
    public async Task Entity_summary_handles_blank_and_encoded_names(string view)
    {
        foreach (var name in new[] { " ", "<fixture>" })
        {
            object model = view == "AccessRules/Create"
                ? new AccessRuleEditViewModel { Name = name }
                : new GroupEditViewModel { Name = name };
            var html = await RenderAsync(view, model);
            Assert.DoesNotContain("<fixture>", html);
            var expected = name == " " ? "Não definido" : "<fixture>";
            Assert.Contains($"<strong>{expected}</strong>", WebUtility.HtmlDecode(html));
        }
    }

    [Fact]
    public async Task Card_without_id_shows_new_record_instead_of_zero()
    {
        var html = await RenderAsync("Cards/Edit", new CardEditViewModel { Id = null });
        Assert.Contains("<strong>Novo</strong>", html);
    }

    [Fact]
    public async Task Logout_without_a_model_still_explains_the_session_end()
    {
        var html = await RenderAsync("Auth/Logout", null!);
        Assert.Contains("O contexto autenticado foi removido", html);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<notice>")]
    public async Task Error_uses_default_text_only_when_message_is_absent(string message)
    {
        var html = await RenderAsync("Shared/Error", new ErrorViewModel { Message = message });
        Assert.DoesNotContain("<notice>", html);
        Assert.Contains(message == "" ? "Não foi possível concluir a operação." : message, WebUtility.HtmlDecode(html));
    }

    [Fact]
    public async Task Access_log_distinguishes_missing_information_from_escaped_text()
    {
        var html = await RenderAsync("AccessLogs/Index", new AccessLogListViewModel
        {
            AccessLogs = [new AccessLogViewModel { Info = " " }, new AccessLogViewModel { Info = "<detail>" }]
        });
        Assert.Contains("<td>-</td>", html);
        Assert.Contains("<td>&lt;detail&gt;</td>", html);
    }

    [Theory]
    [InlineData("Session/Status")]
    [InlineData("PushCenter/Index")]
    [InlineData("ProductSpecific/Index")]
    [InlineData("DocumentedFeatures/Index")]
    public async Task Unclassified_feedback_is_informational_and_encoded(string view)
    {
        const string message = "<notice>";
        object model = view switch
        {
            "Session/Status" => new SessionStatusViewModel { StatusMessage = message, StatusType = null! },
            "PushCenter/Index" => new PushEventListViewModel { StatusMessage = message, StatusType = null! },
            "ProductSpecific/Index" => new ProductSpecificViewModel { ResultMessage = message, ResultStatusType = " " },
            "DocumentedFeatures/Index" => new DocumentedFeaturesViewModel { ResultMessage = message, ResultStatusType = " ", AlarmActive = false },
            _ => throw new ArgumentOutOfRangeException(nameof(view))
        };
        var html = await RenderAsync(view, model);
        Assert.Matches(@"<div[^>]*alert-info[^>]*>\s*&lt;notice&gt;\s*</div>", html);
        if (model is DocumentedFeaturesViewModel)
            Assert.Contains("Ativo: nao", html);
    }

    [Theory]
    [InlineData("PushCenter/Index")]
    [InlineData("OfficialEvents/Index")]
    public async Task Missing_payload_never_falls_back_to_raw_event_data(string view)
    {
        var id = Guid.NewGuid();
        const string raw = "private-fixture";
        object model = view == "PushCenter/Index"
            ? new PushEventListViewModel { Events = [new PushEventViewModel { EventId = id, Payload = null!, RawJson = raw }] }
            : new MonitorWebhookListViewModel { Events = [new WebhookEventViewModel { EventId = id, Payload = null!, RawJson = raw }] };
        var html = await RenderAsync(view, model);
        Assert.Contains(id.ToString(), html);
        Assert.DoesNotContain(raw, html);
    }
}
