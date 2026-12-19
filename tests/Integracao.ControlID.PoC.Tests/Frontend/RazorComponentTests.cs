using System.Net;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Navigation;
using Integracao.ControlID.PoC.ViewModels.AccessLogs;
using Integracao.ControlID.PoC.ViewModels.BiometricTemplates;
using Integracao.ControlID.PoC.ViewModels.ChangeLogs;
using Integracao.ControlID.PoC.ViewModels.Devices;
using Integracao.ControlID.PoC.ViewModels.Errors;
using Integracao.ControlID.PoC.ViewModels.Logo;
using Integracao.ControlID.PoC.ViewModels.Media;
using Integracao.ControlID.PoC.ViewModels.Monitor;
using Push = Integracao.ControlID.PoC.ViewModels.Push;
using Integracao.ControlID.PoC.ViewModels.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Integracao.ControlID.PoC.Tests.Frontend;

// Component rendering includes tag helpers, but does not imply a routable controller action.
public sealed partial class RazorComponentTests(PocWebApplicationFactory factory) : IClassFixture<PocWebApplicationFactory>
{
    private async Task<string> RenderAsync(string path, object model,
        Action<ViewDataDictionary, ITempDataDictionary>? configure = null, ISession? session = null,
        RouteData? routeData = null, IServiceProvider? hostServices = null, bool includeLayout = false,
        HtmlHelperOptions? htmlOptions = null, Action<HttpContext>? configureRequest = null)
    {
        await using var scope = (hostServices ?? factory.Services).CreateAsyncScope();
        var services = scope.ServiceProvider;
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Host = new HostString("localhost");
        if (session is not null)
            http.Session = session;
        http.Request.Scheme = "https";
        http.SetEndpoint(new Endpoint(null, EndpointMetadataCollection.Empty, "component"));
        var routes = routeData ?? new RouteData();
        if (routeData is null)
        {
            routes.Values["controller"] = path.Split('/')[0];
            routes.Values["action"] = path.Split('/')[1];
        }
        http.Request.RouteValues = routes.Values;
        configureRequest?.Invoke(http);
        var action = new ActionContext(http, routes, new ActionDescriptor());
        var engine = services.GetRequiredService<ICompositeViewEngine>();
        var view = engine.GetView(null, $"/Views/{path}.cshtml", isMainPage: includeLayout).View;
        Assert.NotNull(view);
        var data = new ViewDataDictionary(services.GetRequiredService<IModelMetadataProvider>(), action.ModelState)
        {
            Model = model
        };
        var temp = services.GetRequiredService<ITempDataDictionaryFactory>().GetTempData(http);
        configure?.Invoke(data, temp);
        using var writer = new StringWriter();
        await view.RenderAsync(new ViewContext(action, view, data, temp, writer, htmlOptions ?? new HtmlHelperOptions()));
        return writer.ToString();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Session_components_keep_token_private_and_distinguish_expiration(bool active)
    {
        var session = new SessionLocal
        {
            Id = 7,
            IsActive = active,
            SessionString = Guid.NewGuid().ToString("N"),
            Username = "fixture-operator",
            DeviceName = active ? "fixture-terminal" : "",
            DeviceSerial = active ? "serial-7" : "",
            ExpiresAt = active ? new DateTime(2030, 2, 3, 8, 15, 0) : null
        };
        var list = await RenderAsync("Session/Index", new[] { session });
        var detail = await RenderAsync("Session/Details", session);
        var confirmation = await RenderAsync("Session/Delete", session);
        AssertProtectedForm(list, "/Session/Delete/7");
        AssertProtectedForm(detail, "/Session/Delete/7");
        AssertProtectedForm(confirmation, "/Session/DeleteConfirmed/7");
        foreach (var html in new[] { list, detail, confirmation })
        {
            Assert.DoesNotContain(session.SessionString, html);
            Assert.Contains(session.Username, html);
            Assert.Contains("__RequestVerificationToken", html);
        }
        Assert.Contains(session.ExpiresAt?.ToString("dd/MM/yyyy HH:mm") ?? "Sem expiração", WebUtility.HtmlDecode(list));
        Assert.Contains(active ? "Sessão ativa" : "Sessão inativa", WebUtility.HtmlDecode(detail));
        Assert.Contains("Zona de risco", confirmation);
    }

    [Fact]
    public async Task Empty_lists_distinguish_absent_data_from_service_failure()
    {
        var sessions = await RenderAsync("Session/Index", Array.Empty<SessionLocal>());
        Assert.Contains("Nenhuma sessão ativa encontrada.", WebUtility.HtmlDecode(sessions));
        var errors = await RenderAsync("Errors/Index", new ErrorListViewModel());
        Assert.Contains("Nenhum erro registrado.", errors);
        var push = await RenderAsync("Monitor/Push", new MonitorPushListViewModel { ErrorMessage = "fixture-push" });
        var webhook = await RenderAsync("Monitor/Webhook", new MonitorWebhookListViewModel { ErrorMessage = "fixture-hook" });
        Assert.Contains("Nenhum evento push recebido.", push);
        Assert.Contains("Nenhum evento webhook recebido.", webhook);
        Assert.Contains("fixture-push", push);
        Assert.Contains("fixture-hook", webhook);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Error_components_show_correlation_without_internal_stack(bool identified)
    {
        var error = new ErrorViewModel
        {
            Message = "<message>",
            StackTrace = "private-stack-fixture",
            RequestId = identified ? "fixture-77" : "",
            OccurredAt = identified ? DateTime.UnixEpoch : null,
            User = identified ? "fixture-operator" : "",
            AdditionalData = identified ? "fixture-context" : "",
            StatusCode = 503
        };
        var list = await RenderAsync("Errors/Index", new ErrorListViewModel { Errors = [error] });
        var details = await RenderAsync("Errors/Details", error);
        foreach (var html in new[] { list, details })
        {
            Assert.Contains("&lt;message&gt;", html);
            Assert.DoesNotContain(error.StackTrace, html);
            Assert.Contains("503", html);
        }
        Assert.Contains(identified ? "fixture-77" : "Sem request id", details);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(48)]
    [InlineData(49)]
    public async Task Monitor_lists_bound_the_preview_and_encode_the_detail(int length)
    {
        var id = Guid.NewGuid();
        var payload = length == 0 ? "" : "<body>".PadRight(length, 'x');
        var raw = length == 0 ? "" : "<sample-json>";
        var push = new PushEventViewModel { EventId = id, CommandType = "fixture-push", Payload = payload, RawJson = raw };
        var hook = new WebhookEventViewModel { EventId = id, EventType = "fixture-hook", Payload = payload, RawJson = raw };
        foreach (var (path, list, item) in new (string, object, object)[]
        {
            ("Monitor/Push", new MonitorPushListViewModel { Events = [push] }, push),
            ("Monitor/Webhook", new MonitorWebhookListViewModel { Events = [hook] }, hook)
        })
        {
            var summary = await RenderAsync(path, list);
            var detail = await RenderAsync(path + "Details", item);
            Assert.Contains(id.ToString(), summary);
            Assert.Contains(id.ToString(), detail);
            var preview = length == 0 ? "Sem payload" : length == 48 ? payload : payload[..48] + "...";
            Assert.Contains($"<strong>{preview}</strong>", WebUtility.HtmlDecode(summary));
            Assert.DoesNotContain("sample-json", summary);
            if (length > 0)
            {
                Assert.Contains(WebUtility.HtmlEncode(payload), detail);
                Assert.DoesNotContain("<body>", summary);
                Assert.Contains("&lt;sample-json&gt;", detail);
                Assert.DoesNotContain(payload, detail);
            }
            else
            {
                Assert.Contains("Sem payload disponível.", WebUtility.HtmlDecode(detail));
                Assert.Contains("Sem JSON disponível.", WebUtility.HtmlDecode(detail));
            }
        }
    }

    [Theory]
    [InlineData("pending", "warning", 52)]
    [InlineData("delivered", "neutral", 53)]
    [InlineData("received", "neutral", 52)]
    [InlineData("completed", "success", 53)]
    [InlineData("delivery_uncertain", "danger", 53)]
    public async Task Active_lists_report_truncation_and_delivery_state(string status, string tone, int length)
    {
        var payload = "<event>".PadRight(length, 'y');
        var push = await RenderAsync("PushCenter/Index", new Push.PushEventListViewModel
        {
            TotalCount = 7,
            StatusMessage = "fixture-result",
            ErrorMessage = "fixture-warning",
            Events = [new Push.PushEventViewModel { Status = status, Payload = payload, RawJson = "raw-fixture" }]
        });
        var hook = await RenderAsync("OfficialEvents/Index", new MonitorWebhookListViewModel
        {
            TotalCount = 7,
            ErrorMessage = "fixture-warning",
            Events = [new WebhookEventViewModel { Payload = payload, RawJson = "raw-fixture" }]
        });
        Assert.Contains($"app-chip--{tone}\">{status}</span>", push);
        Assert.Contains("fixture-result", push);
        foreach (var html in new[] { push, hook })
        {
            Assert.Contains("fixture-warning", html);
            Assert.Contains("mais recentes de 7 registros", html);
            var preview = length == 52 ? payload : payload[..52] + "...";
            Assert.Contains($"<td>{WebUtility.HtmlEncode(preview)}</td>", html);
            Assert.DoesNotContain("raw-fixture", html);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Device_details_distinguish_missing_values_from_online_metadata(bool known)
    {
        var model = known ? new DeviceViewModel
        {
            Name = "test-reader",
            Status = "online",
            Ip = "192.0.2.1",
            Firmware = "test-fw",
            SerialNumber = "fixture-serial",
            Description = "<info>",
            RegisteredAt = DateTime.UnixEpoch,
            LastSeenAt = DateTime.UnixEpoch.AddDays(1)
        } : new DeviceViewModel();
        var html = await RenderAsync("Devices/Details", model);
        Assert.Contains(known ? "test-reader" : "Dispositivo", html);
        Assert.Contains(known ? "online" : "Status n/d", html);
        Assert.Contains(known ? "&lt;info&gt;" : "<strong>n/d</strong>", html);
        Assert.Contains(model.LastSeenAt?.ToString("dd/MM/yyyy HH:mm") ?? "<strong>-</strong>", WebUtility.HtmlDecode(html));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Biometric_detail_shows_validity_but_not_the_template_value(bool populated)
    {
        const string sample = "synthetic-template-fixture";
        var model = populated ? new BiometricTemplateViewModel
        {
            Template = sample,
            BeginTime = DateTime.UnixEpoch,
            EndTime = DateTime.UnixEpoch.AddDays(1),
            CreatedAt = DateTime.UnixEpoch
        } : new BiometricTemplateViewModel();
        var html = await RenderAsync("BiometricTemplates/Details", model);
        Assert.Contains(model.EndTime?.ToString("dd/MM/yyyy HH:mm") ?? "<dd>-</dd>", WebUtility.HtmlDecode(html));
        Assert.DoesNotContain(sample, html);
        Assert.Contains(populated ? "Conteúdo protegido" : "Não informado", WebUtility.HtmlDecode(html));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Audit_details_encode_device_text_and_identify_missing_timestamps(bool populated)
    {
        DateTime? time = populated ? DateTime.UnixEpoch : null;
        var access = await RenderAsync("AccessLogs/Details", new AccessLogViewModel
        {
            Time = time,
            Info = populated ? "<message>" : "",
            Event = 38
        });
        var change = await RenderAsync("ChangeLogs/Details", new ChangeLogViewModel
        {
            Timestamp = time,
            TableName = "<table-name>",
            OperationType = "modify"
        });
        foreach (var html in new[] { access, change })
            Assert.Contains($"<dd>{time?.ToString("dd/MM/yyyy HH:mm") ?? "-"}</dd>", WebUtility.HtmlDecode(html));
        Assert.Contains(populated ? "&lt;message&gt;" : "<dd>-</dd>", access);
        Assert.Contains("&lt;table-name&gt;", change);
        Assert.Contains("modify", change);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Media_details_reference_photo_by_user_without_embedding_photo_bytes(bool present)
    {
        var html = await RenderAsync("Media/Details", new PhotoViewModel
        {
            Id = 1,
            UserId = 77,
            HasImage = present,
            Base64Image = "photo-fixture"
        });
        Assert.DoesNotContain("photo-fixture", html);
        if (present)
        {
            Assert.Contains("src=\"/Media/Download/77\"", html);
            Assert.Contains("alt=\"Foto do usuário 77\"", WebUtility.HtmlDecode(html));
        }
        else
        {
            Assert.DoesNotContain("<img ", html);
            Assert.Contains("Sem imagem", html);
        }
    }

    [Theory]
    [InlineData(false, "AQID", false)]
    [InlineData(true, "", false)]
    [InlineData(true, "AQID", true)]
    public async Task Logo_preview_requires_occupied_slot_and_content(bool occupied, string content, bool preview)
    {
        var html = await RenderAsync("Logo/Details", new LogoViewModel
        {
            Id = 5,
            HasImage = occupied,
            Base64Image = content
        });
        Assert.Contains(occupied ? "Slot preenchido" : "Slot vazio", html);
        if (preview)
        {
            Assert.Contains("src=\"data:image/png;base64,AQID\"", html);
            Assert.Contains("alt=\"Logo do slot 5\"", html);
        }
        else
            Assert.DoesNotContain("<img ", html);
    }

    [Theory]
    [InlineData("Shared/_TopNavigation")]
    [InlineData("Shared/_NavBar")]
    public async Task Navigation_requires_both_route_values_to_mark_a_module_current(string view)
    {
        using var scope = factory.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<NavigationCatalogService>();
        var module = catalog.GetAllModules().First(m => m.Visibility == "primary" && m.Controller != "Home");
        var routes = new RouteData();
        var shell = new PageShellContextViewModel();
        var marker = view.EndsWith("_NavBar", StringComparison.Ordinal) ? "app-nav-link is-active" : "app-nav-module is-active";
        var empty = await RenderAsync(view, shell, routeData: routes);
        Assert.DoesNotContain(marker, empty);
        Assert.Contains($"data-module-key=\"{module.Key}\"", empty);
        routes.Values["action"] = module.Action;
        Assert.DoesNotContain(marker, await RenderAsync(view, shell, routeData: routes));
        routes.Values.Remove("action");
        routes.Values["controller"] = module.Controller.ToLowerInvariant();
        var partial = await RenderAsync(view, shell, routeData: routes);
        Assert.DoesNotContain(marker, partial);
        routes.Values["action"] = module.Action.ToLowerInvariant();
        var complete = await RenderAsync(view, shell, routeData: routes);
        Assert.Equal(2, complete.Split(marker).Length);
        var link = complete[complete.IndexOf(marker, StringComparison.Ordinal)..];
        Assert.Contains($"data-module-key=\"{module.Key}\"", link[..link.IndexOf("</a>", StringComparison.Ordinal)]);
    }

    [Fact]
    public async Task Login_without_return_path_posts_back_to_the_local_root()
    {
        var login = await RenderAsync("Auth/LocalLogin", new ViewModels.Auth.LoginViewModel());
        AssertProtectedForm(login, "/Auth/LocalLogin?returnUrl=%2F");
    }

    [Theory]
    [InlineData(null, null, "Home", "Index")]
    [InlineData("Home", null, "Home", "Index")]
    [InlineData("Users", null, "Users", "Index")]
    [InlineData(null, "About", "Home", "About")]
    public async Task Layout_defaults_only_missing_route_values(
        string? controller, string? action, string expectedController, string expectedAction)
    {
        var routes = new RouteData();
        if (controller != null)
            routes.Values["controller"] = controller;
        if (action != null)
            routes.Values["action"] = action;
        var html = await RenderAsync("Home/About", new object(), routeData: routes,
            session: new TestSupport.TestSession(), includeLayout: true);
        var body = System.Text.RegularExpressions.Regex.Match(html, @"<body\b[^>]*>").Value;
        Assert.Contains($"data-controller=\"{expectedController}\"", body);
        Assert.Contains($"data-action=\"{expectedAction}\"", body);
        Assert.Contains("Sobre a PoC Control iD", html);
    }

    [Fact]
    public async Task Ad_mode_without_result_type_displays_an_informational_status()
    {
        var html = await RenderAsync("Media/AdMode", new AdVideoManageViewModel
        {
            ResultStatusType = " ",
            ResultMessage = "<notice>"
        });
        var notice = System.Text.RegularExpressions.Regex.Match(html, @"<div\b[^>]*>\s*&lt;notice&gt;\s*</div>").Value;
        Assert.Contains("alert-info", notice);
        Assert.Contains("role=\"status\"", notice);
        Assert.DoesNotContain("data-outcome=\"success\"", html);
    }

    [Fact]
    public async Task Login_encodes_the_return_path_as_a_single_form_parameter()
    {
        var login = await RenderAsync("Auth/LocalLogin", new ViewModels.Auth.LoginViewModel(),
            (data, _) => data["ReturnUrl"] = "/Users?name=A&B=1");
        AssertProtectedForm(login, "/Auth/LocalLogin?returnUrl=%2FUsers%3Fname%3DA%26B%3D1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Navigation_expands_current_domain_or_first_by_default(bool selected)
    {
        using var scope = factory.Services.CreateScope();
        var domains = scope.ServiceProvider.GetRequiredService<NavigationCatalogService>().GetDomains();
        var domain = selected ? domains.Skip(1).First(d => d.Modules.Any(m => m.Visibility == "primary")) : domains.First();
        var module = domain.Modules.First(m => m.Visibility == "primary");
        var html = await RenderAsync("Shared/_NavBar", new PageShellContextViewModel
        {
            CurrentDomain = selected ? domain : null,
            CurrentModule = selected ? module : null
        });
        foreach (var item in domains)
        {
            var expanded = item.Id == domain.Id ? "true" : "false";
            Assert.Contains($"data-group-toggle=\"{item.Id}\" aria-expanded=\"{expanded}\"", html);
        }
        Assert.Contains($"data-module-key=\"{module.Key}\"", html);
        if (selected)
            Assert.Contains("app-nav-link is-active", html);
    }
}
