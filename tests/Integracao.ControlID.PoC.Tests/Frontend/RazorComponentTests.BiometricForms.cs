using System.Net;
using Integracao.ControlID.PoC.ViewModels.Auth;
using Integracao.ControlID.PoC.ViewModels.BiometricTemplates;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Theory]
    [InlineData("Create", 0)]
    [InlineData("Create", 73)]
    [InlineData("Edit", 0)]
    [InlineData("Edit", 73)]
    public async Task Biometric_forms_bind_owner_and_validity_but_only_edit_posts_identity(string action, int userId)
    {
        var model = new BiometricTemplateEditViewModel
        {
            Id = action == "Edit" ? 412 : null,
            UserId = userId,
            Template = "</textarea><fixture>"
        };
        var html = await RenderAsync($"BiometricTemplates/{action}", model);

        AssertProtectedForm(html, $"/BiometricTemplates/{action}");
        Assert.Contains($"<strong>{(userId == 0 ? "Não definido" : "73")}</strong>", WebUtility.HtmlDecode(html));
        Assert.Contains("name=\"UserId\"", html);
        foreach (var field in new[] { "BeginTime", "EndTime" })
            Assert.Matches($"<input (?=[^>]*type=\"datetime-local\")[^>]*name=\"{field}\"", html);
        Assert.Contains("&lt;/textarea&gt;&lt;fixture&gt;", html);
        Assert.DoesNotContain(model.Template, html);
        if (action == "Edit")
            Assert.Matches("<input (?=[^>]*type=\"hidden\")(?=[^>]*name=\"Id\")[^>]*value=\"412\"", html);
        else
            Assert.DoesNotContain("name=\"Id\"", html);
    }

    [Fact]
    public async Task Biometric_list_links_by_template_id_and_keeps_content_private_through_confirmation()
    {
        var item = new BiometricTemplateViewModel
        {
            Id = 412,
            UserId = 73,
            Template = "synthetic-template-content",
            BeginTime = DateTime.UnixEpoch,
            CreatedAt = DateTime.UnixEpoch.AddHours(1)
        };
        var list = await RenderAsync("BiometricTemplates/Index", new BiometricTemplateListViewModel { Templates = [item] });
        var details = await RenderAsync("BiometricTemplates/Details", item);
        var delete = await RenderAsync("BiometricTemplates/Delete", new BiometricTemplateDeleteViewModel
        {
            Id = item.Id,
            UserId = item.UserId
        });

        foreach (var action in new[] { "Details", "Edit", "Delete" })
            Assert.Contains($"href=\"/BiometricTemplates/{action}/412\"", list);
        foreach (var html in new[] { list, details })
        {
            Assert.DoesNotContain(item.Template, html);
            Assert.Contains(DateTime.UnixEpoch.ToString("dd/MM/yyyy HH:mm"), WebUtility.HtmlDecode(html));
        }
        Assert.Contains("até -", WebUtility.HtmlDecode(list));
        Assert.Contains("usuário <strong>73</strong>?", WebUtility.HtmlDecode(delete));
        AssertProtectedForm(delete, "/BiometricTemplates/Delete/412");
        Assert.DoesNotContain("name=\"Template\"", delete);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<fixture-error>")]
    public async Task Empty_biometric_list_only_reports_errors_when_supplied(string error)
    {
        var html = await RenderAsync("BiometricTemplates/Index", new BiometricTemplateListViewModel { ErrorMessage = error });

        var text = WebUtility.HtmlDecode(html);
        Assert.Equal(error.Length == 0, text.Contains("Nenhum template biométrico encontrado nesta página.", StringComparison.Ordinal));
        Assert.Equal(error.Length == 0, text.Contains("0 templates", StringComparison.Ordinal));
        Assert.DoesNotContain("/BiometricTemplates/Delete/", html);
        if (error.Length == 0)
            Assert.DoesNotContain("alert-danger", html);
        else
            Assert.Contains("role=\"alert\">&lt;fixture-error&gt;", html);
    }

    [Fact]
    public async Task Home_information_identifies_the_project_and_links_to_its_issue_tracker_safely()
    {
        var about = await RenderAsync("Home/About", new object());
        var contact = await RenderAsync("Home/Contact", new object());

        Assert.Contains("Sobre a PoC Control iD", about);
        Assert.Contains("explorar a API Control iD", about);
        Assert.Contains("Suporte do projeto", contact);
        Assert.Contains("integracao-controlid-poc/issues\" target=\"_blank\" rel=\"noopener noreferrer\"", contact);
    }

    [Fact]
    public async Task Access_denied_offers_local_account_switch_without_prompting_for_device_credentials()
    {
        var html = await RenderAsync("Auth/AccessDenied", new object());

        Assert.Contains("Acesso negado", html);
        Assert.Contains("href=\"/Auth/LocalLogin\"", html);
        Assert.Contains("Voltar ao painel", html);
        Assert.DoesNotContain("type=\"password\"", html);
    }

    [Fact]
    public async Task Local_account_forms_protect_posts_and_use_distinct_password_fields()
    {
        const string username = "fixture<operator>";
        var login = await RenderAsync("Auth/LocalLogin", new LoginViewModel { Username = username });
        var register = await RenderAsync("Auth/Register", new RegisterViewModel { Username = username });
        var change = await RenderAsync("Auth/ChangePassword", new ChangePasswordViewModel { Username = username });

        AssertProtectedForm(login, "/Auth/LocalLogin?returnUrl=%2F");
        AssertProtectedForm(register, "/Auth/Register");
        AssertProtectedForm(change, "/Auth/ChangePassword");
        foreach (var html in new[] { login, register, change })
        {
            Assert.Contains("value=\"fixture&lt;operator&gt;\"", html);
            Assert.Contains("autocomplete=\"off\"", html);
        }
        AssertCredentialInputs(login, "Password");
        AssertCredentialInputs(register, "Password", "ConfirmPassword");
        AssertCredentialInputs(change, "CurrentPassword", "NewPassword", "ConfirmPassword");
    }

    [Theory]
    [InlineData(true, "synthetic-session-marker-4821", "synt...4821")]
    [InlineData(true, "abc123", "******")]
    [InlineData(false, "unused-marker", "-")]
    public async Task Device_status_masks_session_and_requires_post_for_logout(bool active, string marker, string expected)
    {
        var model = new AuthStatusViewModel
        {
            IsAuthenticated = active,
            DeviceAddress = active ? "reader.invalid" : null,
            SessionString = active ? marker : null
        };
        var html = WebUtility.HtmlDecode(await RenderAsync("Auth/Status", model));

        Assert.Contains(active ? "reader.invalid" : "Não definido", html);
        Assert.Contains(active ? "Disponível" : "Ausente", html);
        Assert.Contains(active ? "Não verificada" : "Pendente", html);
        Assert.Contains("Sair do equipamento", html);
        Assert.Contains($"<code>{expected}</code>", html);
        Assert.DoesNotContain(marker, html);
        AssertProtectedForm(html, "/Auth/Logout");
    }

    [Fact]
    public async Task Device_status_encodes_unclassified_feedback_as_information()
    {
        var html = await RenderAsync("Auth/Status", new AuthStatusViewModel(),
            (_, temp) => temp["StatusMessage"] = "<fixture>");
        Assert.Contains("alert-info", html);
        Assert.Contains("&lt;fixture&gt;", html);
    }

    private static void AssertProtectedForm(string html, string action)
    {
        var form = Assert.Single(html.Split("<form ").Skip(1)).Split("</form>")[0];
        Assert.Contains($"action=\"{action}\"", form);
        Assert.Contains("method=\"post\"", form);
        Assert.Equal(2, form.Split("name=\"__RequestVerificationToken\"").Length);
    }

    private static void AssertCredentialInputs(string html, params string[] fields)
    {
        foreach (var field in fields)
        {
            Assert.Matches($"<input (?=[^>]*type=\"password\")[^>]*name=\"{field}\"", html);
            Assert.Contains($"data-valmsg-for=\"{field}\"", html);
        }
    }
}
