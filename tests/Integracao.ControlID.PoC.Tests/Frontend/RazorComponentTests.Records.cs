using System.Net;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.ViewModels.Cards;
using Integracao.ControlID.PoC.ViewModels.Devices;
using Integracao.ControlID.PoC.ViewModels.QRCodes;
using Integracao.ControlID.PoC.ViewModels.Users;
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

public sealed partial class RazorComponentTests
{
    [Fact]
    public async Task DirectoryLayout_RendersPaginationOnceWithEncodedFilter()
    {
        var html = await RenderAsync("Users/Index", new UserListViewModel(),
            session: new TestSupport.TestSession(), includeLayout: true, configureRequest: http =>
            {
                http.Request.Path = "/Users";
                http.Request.PathBase = "/poc";
                http.Request.QueryString = new QueryString("?filter=A%26B&filter=C&Page=2&page=3");
                http.Items[OfficialObjectPaging.CurrentPageItemKey] = 2;
                http.Items[OfficialObjectPaging.HasNextPageItemKey] = true;
            });
        var main = WebUtility.HtmlDecode(html.Split("<main ")[1].Split("</main>")[0]);
        Assert.Equal(2, main.Split("href=\"/poc/Users?filter=A%26B&filter=C&page=1\" rel=\"prev\"").Length);
        Assert.Equal(2, main.Split("href=\"/poc/Users?filter=A%26B&filter=C&page=3\" rel=\"next\"").Length);
    }

    [Theory]
    [InlineData("Users", "Nenhum usuário encontrado")]
    [InlineData("Cards", "Nenhum cartão encontrado")]
    [InlineData("QRCodes", "Nenhum QR Code encontrado")]
    [InlineData("Devices", "Nenhum dispositivo encontrado")]
    public async Task Empty_record_lists_preserve_query_errors_without_row_actions(string controller, string empty)
    {
        const string error = "Consulta indisponivel";
        object model = controller switch
        {
            "Users" => new UserListViewModel { ErrorMessage = error },
            "Cards" => new CardListViewModel { ErrorMessage = error },
            "QRCodes" => new QRCodeListViewModel { ErrorMessage = error },
            "Devices" => new DeviceListViewModel { ErrorMessage = error },
            _ => throw new ArgumentOutOfRangeException(nameof(controller))
        };

        var html = await RenderAsync($"{controller}/Index", model);
        Assert.Contains(error, html);
        Assert.DoesNotContain(empty, WebUtility.HtmlDecode(html));
        Assert.DoesNotContain("/Delete/", html);
    }

    [Theory]
    [InlineData("ACTIVE", "success")]
    [InlineData("1", "success")]
    [InlineData("0", "warning")]
    public async Task Users_and_cards_show_status_and_validity_consistently(string status, string tone)
    {
        var start = new DateTime(2031, 3, 12, 8, 15, 0);
        var end = start.AddHours(8);
        var created = start.AddDays(-1);
        var user = new UserViewModel
        {
            Id = 42,
            Registration = "reg-42",
            Email = "fixture@example.invalid",
            Status = status,
            BeginTime = start,
            EndTime = end,
            CreatedAt = created
        };
        var card = new CardViewModel
        {
            Id = 73,
            UserId = user.Id,
            Value = "card-73",
            Type = "RFID",
            Status = status,
            BeginTime = start,
            EndTime = end,
            CreatedAt = created
        };

        var users = await RenderAsync("Users/Index", new UserListViewModel { Users = [user] });
        var cards = await RenderAsync("Cards/Index", new CardListViewModel { Cards = [card] });
        var userDetail = await RenderAsync("Users/Details", user);
        var cardDetail = await RenderAsync("Cards/Details", card);
        Assert.Contains(user.Email, userDetail);
        Assert.Contains(card.Value, cardDetail);
        foreach (var list in new[] { users, cards })
            Assert.Contains($"app-chip--{tone}\">{status}</span>", list);
        foreach (var html in new[] { users, cards, userDetail, cardDetail })
        {
            Assert.Contains(start.ToString("dd/MM/yyyy HH:mm"), html);
            Assert.Contains(end.ToString("dd/MM/yyyy HH:mm"), html);
            Assert.Contains(created.ToString("dd/MM/yyyy HH:mm"), html);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task User_and_device_edits_distinguish_missing_fields_and_keep_credentials_private(bool populated)
    {
        var user = new UserEditViewModel
        {
            Id = 42,
            Name = populated ? "fixture-user" : " ",
            Registration = populated ? "reg-42" : "",
            Password = Guid.NewGuid().ToString("N")
        };
        var device = new DeviceEditViewModel
        {
            Id = 73,
            Name = populated ? "fixture-device" : " ",
            Ip = populated ? "192.0.2.73" : ""
        };
        var userHtml = WebUtility.HtmlDecode(await RenderAsync("Users/Edit", user));
        var deviceHtml = WebUtility.HtmlDecode(await RenderAsync("Devices/Edit", device));
        Assert.Contains("type=\"password\"", userHtml);
        Assert.DoesNotContain(user.Password, userHtml);
        Assert.Contains(populated ? user.Registration : "Não definida", userHtml);
        Assert.Contains(populated ? device.Ip : "Não definido", deviceHtml);
        foreach (var html in new[] { userHtml, deviceHtml })
        {
            Assert.Contains("name=\"Id\"", html);
            Assert.Contains("__RequestVerificationToken", html);
        }
    }

    [Fact]
    public async Task Device_inventory_only_links_rows_with_an_explicit_identity()
    {
        var scenario = new GuardianApi.DeviceScenario();
        scenario.Handler.EnqueueJson("""{"devices":[{"name":"A"},{"name":"B","id":"bad"},{"name":"C","id":0}]}""");
        using var controller = scenario.Attach(new DevicesController(scenario.Api,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DevicesController>.Instance));
        var model = GuardianApi.DeviceScenario.Model<DeviceListViewModel>(await controller.Index());
        var html = await RenderAsync("Devices/Index", model);
        var rows = html.Split("<tbody>")[1].Split("<tr>").Skip(1).Select(row => row.Split("</tr>")[0]).ToArray();
        Assert.Equal(3, rows.Length);
        Assert.All(rows.Take(2), row =>
        {
            Assert.Contains("Sem ID", row);
            Assert.DoesNotContain("href=", row);
        });
        foreach (var action in new[] { "Details", "Edit", "Delete" })
            Assert.Contains($"/Devices/{action}/0", rows[2]);
    }

    [Theory]
    [InlineData("ONLINE", "success")]
    [InlineData("offline", "warning")]
    public async Task Device_inventory_shows_connection_status_and_last_contact(string status, string tone)
    {
        var registered = new DateTime(2030, 2, 1, 10, 30, 0);
        var device = new DeviceViewModel
        {
            Id = 73,
            Name = "fixture-device",
            Status = status,
            RegisteredAt = registered,
            LastSeenAt = registered.AddMinutes(5)
        };
        var html = await RenderAsync("Devices/Index", new DeviceListViewModel { Devices = [device] });
        Assert.Contains($"app-chip--{tone}\">{status}</span>", html);
        Assert.Contains(registered.ToString("dd/MM/yyyy HH:mm"), html);
        Assert.Contains(registered.AddMinutes(5).ToString("dd/MM/yyyy HH:mm"), html);
    }

    [Theory]
    [InlineData("Create", false)]
    [InlineData("Create", true)]
    [InlineData("Edit", false)]
    [InlineData("Edit", true)]
    public async Task Credential_forms_bind_owner_and_encode_preview(string action, bool populated)
    {
        long? id = action == "Edit" ? 73 : null;
        var owner = populated ? 42 : 0;
        var value = populated ? "fixture<73>" : "";
        var qr = new QRCodeEditViewModel { Id = id, UserId = owner, Value = value };
        var card = new CardEditViewModel { Id = id, UserId = owner, Value = value, Type = populated ? "RFID" : "" };
        var qrHtml = await RenderAsync($"QRCodes/{action}", qr);
        var cardHtml = await RenderAsync($"Cards/{action}", card);
        foreach (var html in new[] { qrHtml, cardHtml })
        {
            Assert.Contains("__RequestVerificationToken", html);
            Assert.Contains("name=\"UserId\"", html);
            Assert.Contains("name=\"Value\"", html);
            Assert.DoesNotContain("fixture<73>", html);
            Assert.Contains(populated ? "<strong>fixture<73></strong>" : "<strong>Não definido</strong>",
                WebUtility.HtmlDecode(html));
            if (id.HasValue)
                Assert.Contains("name=\"Id\"", html);
        }
    }

    [Fact]
    public async Task Qr_list_and_details_show_the_same_owner_and_encoded_value()
    {
        var qr = new QRCodeViewModel { Id = 73, UserId = 42, Value = "fixture<73>" };
        var list = await RenderAsync("QRCodes/Index", new QRCodeListViewModel { QRCodes = [qr] });
        var detail = await RenderAsync("QRCodes/Details", qr);
        Assert.Contains("<td>42</td>", list);
        Assert.Contains("<strong>42</strong>", detail);
        foreach (var html in new[] { list, detail })
        {
            Assert.Contains("fixture&lt;73&gt;", html);
            Assert.DoesNotContain(qr.Value, html);
        }
    }

    [Fact]
    public async Task Record_deletion_requires_protected_post_and_identifies_the_selected_record()
    {
        const string label = "fixture<73>";
        var user = await RenderAsync("Users/Delete", new UserDeleteViewModel { Id = 73, Name = label, Registration = "reg-73" });
        var device = await RenderAsync("Devices/Delete", new DeviceDeleteViewModel { Id = 73, Name = label });
        var qr = await RenderAsync("QRCodes/Delete", new QRCodeDeleteViewModel { Id = 73, UserId = 42, Value = label });
        var card = await RenderAsync("Cards/Delete", new CardDeleteViewModel { Id = 73, UserId = 42, Value = label });
        Assert.Contains("reg-73", user);
        Assert.Contains("<strong>42</strong>", qr);
        Assert.Contains("<strong>42</strong>", card);
        foreach (var html in new[] { user, device, qr, card })
        {
            Assert.Contains("fixture&lt;73&gt;", html);
            Assert.DoesNotContain(label, html);
            Assert.Contains("method=\"post\"", html);
            Assert.Contains("__RequestVerificationToken", html);
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(3, false)]
    public async Task Official_pagination_replaces_page_and_preserves_filter(int page, bool hasNext)
    {
        if (page == 1 && !hasNext)
        {
            var single = await RenderAsync("Shared/_OfficialObjectPagination", new object());
            Assert.DoesNotContain("<nav", single);
            return;
        }

        // The partial reads paging state from HttpContext, not from the view model.
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Path = "/Users";
        http.Request.QueryString = new QueryString($"?filter=A%26B&page={page}");
        http.Items[OfficialObjectPaging.CurrentPageItemKey] = page;
        http.Items[OfficialObjectPaging.HasNextPageItemKey] = hasNext;
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var engine = services.GetRequiredService<ICompositeViewEngine>();
        var view = engine.GetView(null, "/Views/Shared/_OfficialObjectPagination.cshtml", false).View;
        Assert.NotNull(view);
        var data = new ViewDataDictionary(services.GetRequiredService<IModelMetadataProvider>(), action.ModelState);
        var temp = services.GetRequiredService<ITempDataDictionaryFactory>().GetTempData(http);
        using var writer = new StringWriter();
        await view.RenderAsync(new ViewContext(action, view, data, temp, writer, new HtmlHelperOptions()));

        var html = WebUtility.HtmlDecode(writer.ToString());
        Assert.Contains($"Página {page} · até {OfficialObjectPaging.PageSize}", html);
        if (page > 1)
            Assert.Contains($"href=\"/Users?filter=A%26B&page={page - 1}\" rel=\"prev\"", html);
        else
            Assert.DoesNotContain("rel=\"prev\"", html);
        if (hasNext)
            Assert.Contains($"href=\"/Users?filter=A%26B&page={page + 1}\" rel=\"next\"", html);
        else
            Assert.DoesNotContain("rel=\"next\"", html);
    }
}
