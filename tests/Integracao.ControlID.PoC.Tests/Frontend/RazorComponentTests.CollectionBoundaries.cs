using System.Net;
using Integracao.ControlID.PoC.ViewModels.AccessLogs;
using Integracao.ControlID.PoC.ViewModels.AccessRules;
using Integracao.ControlID.PoC.ViewModels.BiometricTemplates;
using Integracao.ControlID.PoC.ViewModels.Cards;
using Integracao.ControlID.PoC.ViewModels.Catra;
using Integracao.ControlID.PoC.ViewModels.ChangeLogs;
using Integracao.ControlID.PoC.ViewModels.Config;
using Integracao.ControlID.PoC.ViewModels.Devices;
using Integracao.ControlID.PoC.ViewModels.Errors;
using Integracao.ControlID.PoC.ViewModels.Groups;
using Integracao.ControlID.PoC.ViewModels.Logo;
using Integracao.ControlID.PoC.ViewModels.Media;
using Integracao.ControlID.PoC.ViewModels.Monitor;
using Integracao.ControlID.PoC.ViewModels.QRCodes;
using Integracao.ControlID.PoC.ViewModels.RemoteActions;
using Integracao.ControlID.PoC.ViewModels.Users;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Theory]
    [InlineData("AccessLogs", "0 eventos", "Nenhum registro de acesso encontrado")]
    [InlineData("AccessRules", "0 regras", "Nenhuma regra de acesso encontrada")]
    [InlineData("BiometricTemplates", "0 templates", "Nenhum template biométrico encontrado")]
    [InlineData("Cards", "0 cartões", "Nenhum cartão encontrado")]
    [InlineData("Catra", "0 eventos", "Nenhum evento de catraca encontrado")]
    [InlineData("ChangeLogs", "0 mudanças", "Nenhum log de alteração encontrado")]
    [InlineData("Config", "0 itens", "Nenhuma configuração encontrada nesta página")]
    [InlineData("Devices", "0 equipamentos", "Nenhum dispositivo encontrado")]
    [InlineData("Errors", "0 incidentes", "Nenhum erro registrado")]
    [InlineData("Groups", "0 grupos", "Nenhum grupo encontrado")]
    [InlineData("Logo", "0 slots", "Nenhum logo encontrado")]
    [InlineData("Media", "0 imagens", "Nenhuma foto encontrada")]
    [InlineData("QRCodes", "0 códigos", "Nenhum QR Code encontrado")]
    [InlineData("RemoteActions", "0 ações", "Nenhuma ação remota registrada")]
    [InlineData("Users", "0 registros", "Nenhum usuário encontrado")]
    public async Task MissingCollection_RendersZeroCountAndEmptyState(string controller, string count, string message)
    {
        // Exercise defensive view rendering independently of the controller's default collection.
        object model = controller switch
        {
            "AccessLogs" => new AccessLogListViewModel { AccessLogs = null! },
            "AccessRules" => new AccessRuleListViewModel { AccessRules = null! },
            "BiometricTemplates" => new BiometricTemplateListViewModel { Templates = null! },
            "Cards" => new CardListViewModel { Cards = null! },
            "Catra" => new CatraEventListViewModel { CatraEvents = null! },
            "ChangeLogs" => new ChangeLogListViewModel { ChangeLogs = null! },
            "Config" => new ConfigListViewModel { Configs = null! },
            "Devices" => new DeviceListViewModel { Devices = null! },
            "Errors" => new ErrorListViewModel { Errors = null! },
            "Groups" => new GroupListViewModel { Groups = null! },
            "Logo" => new LogoListViewModel { Logos = null! },
            "Media" => new PhotoListViewModel { Photos = null! },
            "QRCodes" => new QRCodeListViewModel { QRCodes = null! },
            "RemoteActions" => new RemoteActionListViewModel { Actions = null! },
            "Users" => new UserListViewModel { Users = null! },
            _ => throw new ArgumentOutOfRangeException(nameof(controller))
        };

        var html = WebUtility.HtmlDecode(await RenderAsync($"{controller}/Index", model));
        Assert.Contains(count, html);
        Assert.Contains(message, html);
        Assert.DoesNotContain("btn-danger", html);
    }

    [Theory]
    [InlineData("active", true, true)]
    [InlineData("1", true, false)]
    [InlineData("inactive", false, true)]
    [InlineData("", false, false)]
    public async Task UserListAndDetails_AgreeOnStatusDatesAndEscaping(string status, bool active, bool complete)
    {
        var user = new UserViewModel
        {
            Id = 71,
            Name = complete ? "<fixture>" : "",
            Email = complete ? "fixture@example.test" : "",
            Status = status,
            BeginTime = complete ? DateTime.UnixEpoch : null,
            EndTime = complete ? DateTime.UnixEpoch.AddDays(1) : null,
            CreatedAt = complete ? DateTime.UnixEpoch.AddDays(-1) : null
        };
        var list = await RenderAsync("Users/Index", new UserListViewModel { Users = [user] });
        var details = await RenderAsync("Users/Details", user);
        foreach (var html in new[] { list, details })
        {
            Assert.DoesNotContain("<fixture>", html);
            Assert.Contains(active ? "app-chip--success" : "app-chip--warning", html);
            if (complete)
            {
                Assert.Contains("&lt;fixture&gt;", html);
                foreach (var date in new[] { user.BeginTime, user.EndTime, user.CreatedAt })
                    Assert.Contains(date?.ToString("dd/MM/yyyy HH:mm")!, html);
            }
            else
                Assert.Contains(">-<", html);
        }
        Assert.Contains(complete ? user.Email : ">n/d<", details);
        if (status.Length == 0)
            Assert.Contains("Status n/d", details);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("active", false)]
    [InlineData("blocked", true)]
    public async Task CredentialDates_AgreeAcrossListAndDetailsWithoutRevealingTemplate(string status, bool dated)
    {
        DateTime? start = dated ? DateTime.UnixEpoch : null;
        var card = new CardViewModel
        {
            Status = status,
            BeginTime = start,
            EndTime = start?.AddDays(1),
            CreatedAt = start?.AddDays(-1)
        };
        var template = new BiometricTemplateViewModel
        {
            Template = "fixture-not-for-display",
            BeginTime = card.BeginTime,
            EndTime = card.EndTime,
            CreatedAt = card.CreatedAt
        };

        var cards = await RenderAsync("Cards/Index", new CardListViewModel { Cards = [card] });
        Assert.Contains(status == "blocked" ? "app-chip--warning" : "app-chip--success", cards);
        var templates = await RenderAsync("BiometricTemplates/Index",
            new BiometricTemplateListViewModel { Templates = [template] });
        var details = await RenderAsync("BiometricTemplates/Details", template);
        Assert.Contains("Conteúdo protegido", WebUtility.HtmlDecode(details));
        foreach (var html in new[] { cards, templates, details, await RenderAsync("Cards/Details", card) })
        {
            Assert.DoesNotContain(template.Template, html);
            if (dated)
            {
                Assert.Contains("31/12/1969 00:00", html);
                Assert.Contains("01/01/1970 00:00", html);
                Assert.Contains("02/01/1970 00:00", html);
            }
            else
                Assert.Contains(">-<", html);
        }
    }

    [Theory]
    [InlineData(0, "Entrada", true)]
    [InlineData(1, "Saída", false)]
    [InlineData(87, "87", true)]
    public async Task Turnstile_PreservesUnknownDirectionAndEncodesEventInfo(int direction, string label, bool dated)
    {
        DateTime? time = dated ? DateTime.UnixEpoch : null;
        var html = await RenderAsync("Catra/Index", new CatraEventListViewModel
        {
            CatraEvents = [new() { Direction = direction, Time = time, CreatedAt = time?.AddHours(1),
                Info = dated ? "<fixture>" : "" }]
        });
        Assert.Contains($">{label}</span>", WebUtility.HtmlDecode(html));
        if (dated)
        {
            Assert.Contains("&lt;fixture&gt;", html);
            Assert.Contains("01/01/1970 00:00", html);
            Assert.Contains("01/01/1970 01:00", html);
        }
        else
            Assert.Equal(3, html.Split("<td>-</td>").Length - 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfficialEvent_EncodesContentAndDistinguishesAbsentIdentifiers(bool complete)
    {
        var html = await RenderAsync("OfficialEvents/Details", new WebhookEventViewModel
        {
            EventType = complete ? "<event>" : "",
            DeviceId = complete ? "<device>" : "",
            UserId = complete ? "<subject>" : "",
            Payload = complete ? "<payload>" : null!,
            RawJson = complete ? "<raw>" : null!
        });
        if (complete)
        {
            foreach (var field in new[] { "event", "device", "subject", "payload", "raw" })
            {
                Assert.DoesNotContain($"<{field}>", html);
                Assert.Contains($"&lt;{field}&gt;", html);
            }
        }
        else
        {
            Assert.Contains("Evento oficial", html);
            Assert.Equal(2, html.Split("<strong>n/d</strong>").Length - 1);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AuditRows_RenderMissingTimestampsAsDashInsteadOfDefaultDate(bool dated)
    {
        DateTime? time = dated ? DateTime.UnixEpoch : null;
        var access = await RenderAsync("AccessLogs/Index", new AccessLogListViewModel
        {
            AccessLogs = [new() { Time = time }]
        });
        var changes = await RenderAsync("ChangeLogs/Index", new ChangeLogListViewModel
        {
            ChangeLogs = [new() { Timestamp = time }]
        });
        var errors = await RenderAsync("Errors/Index", new ErrorListViewModel
        {
            Errors = [new() { OccurredAt = time, User = dated ? "<operator>" : "" }]
        });
        if (dated)
            Assert.Contains("&lt;operator&gt;", errors);
        var expected = dated ? "01/01/1970 00:00" : "-";
        Assert.Contains($"<strong>{expected}</strong>", access);
        Assert.Contains($"<td>{expected}</td>", changes);
        Assert.Contains($"<td>{expected}</td>", errors);
    }
}
