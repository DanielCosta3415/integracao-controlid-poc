using System.Net;
using Integracao.ControlID.PoC.ViewModels.Config;
using Integracao.ControlID.PoC.ViewModels.Logo;
using Integracao.ControlID.PoC.ViewModels.Media;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    private static string SingleProtectedForm(string html)
    {
        var form = Assert.Single(html.Split("<form ").Skip(1)).Split("</form>")[0];
        Assert.Contains("method=\"post\"", form.Split('>')[0]);
        Assert.Contains("name=\"__RequestVerificationToken\"", form);
        return form;
    }

    [Theory]
    [InlineData(0, "Não definido")]
    [InlineData(73, "73")]
    public async Task Photo_upload_shows_destination_and_accepts_jpeg_and_png(long userId, string destination)
    {
        var html = await RenderAsync("Media/Upload", new PhotoUploadViewModel { UserId = userId });
        Assert.Contains($"<strong>{destination}</strong>", WebUtility.HtmlDecode(html));
        var form = SingleProtectedForm(html);
        Assert.Contains("enctype=\"multipart/form-data\"", form);
        Assert.Contains("name=\"UserId\"", form);
        Assert.Contains("name=\"PhotoFile\"", form);
        Assert.Contains("type=\"file\"", form);
        Assert.Contains("accept=\".jpg,.jpeg,.png,image/jpeg,image/png\"", form);
    }

    [Fact]
    public async Task Logo_upload_limits_slot_range_and_accepts_only_png()
    {
        var html = await RenderAsync("Logo/Upload", new LogoUploadViewModel { Id = 8 });
        Assert.Contains("<strong>8</strong>", html);
        var form = SingleProtectedForm(html);
        Assert.Contains("enctype=\"multipart/form-data\"", form);
        Assert.Contains("min=\"1\"", form);
        Assert.Contains("max=\"8\"", form);
        Assert.Contains("name=\"LogoFile\"", form);
        Assert.Contains("type=\"file\"", form);
        Assert.Contains("accept=\".png,image/png\"", form);
    }

    [Fact]
    public async Task Delete_confirmations_encode_targets_and_require_protected_post()
    {
        var photo = await RenderAsync("Media/Delete", new PhotoDeleteViewModel
        {
            Id = 73,
            UserId = 73,
            FileName = "<photo>.jpg"
        });
        var logo = await RenderAsync("Logo/Delete", new LogoDeleteViewModel { Id = 6, FileName = "<logo>.png" });
        var config = await RenderAsync("Config/Delete", new ConfigDeleteViewModel
        {
            Id = 19,
            Group = "<group>",
            Key = "<key>"
        });
        Assert.Contains("&lt;photo&gt;.jpg</strong> do usuário <strong>73</strong>", photo);
        Assert.Contains("&lt;logo&gt;.png</strong> do slot <strong>6</strong>", logo);
        Assert.Contains("&lt;group&gt;</strong> / <strong>&lt;key&gt;</strong>", config);
        Assert.Contains("action=\"/Media/Delete/73\"", SingleProtectedForm(photo));
        Assert.Contains("action=\"/Logo/Delete/6\"", SingleProtectedForm(logo));
        foreach (var html in new[] { photo, logo, config })
        {
            Assert.Contains("alert-warning", html);
            Assert.Contains("btn-danger", SingleProtectedForm(html));
        }
    }

    [Fact]
    public async Task Photo_list_uses_user_ids_for_available_images_without_inlining_bytes()
    {
        var html = await RenderAsync("Media/Index", new PhotoListViewModel
        {
            Photos =
            [
                new() { Id = 1, UserId = 73, HasImage = true, Base64Image = "fixture-bytes" },
                new() { Id = 2, UserId = 74, HasImage = false }
            ],
            ErrorMessage = "<partial>"
        });
        Assert.Contains("&lt;partial&gt;", html);
        Assert.Contains("src=\"/Media/Download/73\"", html);
        Assert.DoesNotContain("fixture-bytes", html);
        foreach (var action in new[] { "Details", "Download", "Delete" })
        {
            Assert.Contains($"href=\"/Media/{action}/73\"", html);
            Assert.DoesNotContain($"/Media/{action}/74", html);
        }
    }

    [Fact]
    public async Task Logo_list_requires_content_for_preview_but_only_occupancy_for_actions()
    {
        var html = await RenderAsync("Logo/Index", new LogoListViewModel
        {
            Logos =
            [
                new() { Id = 1, HasImage = true, Base64Image = "AQID" },
                new() { Id = 2, HasImage = true },
                new() { Id = 3, HasImage = false, Base64Image = "BAUG" },
                new() { Id = 4, ReadFailed = true, HasImage = true }
            ],
            ErrorMessage = "<partial>"
        });
        Assert.Contains("&lt;partial&gt;", html);
        Assert.Contains("src=\"data:image/png;base64,AQID\"", html);
        Assert.DoesNotContain("BAUG", html);
        Assert.DoesNotContain("base64,\"", html);
        Assert.Contains("href=\"/Logo/Delete/2\"", html);
        Assert.DoesNotContain("/Logo/Delete/3", html);
        Assert.Contains("Consulta indispon", html);
        Assert.DoesNotContain("/Logo/Delete/4", html);
    }

    [Theory]
    [InlineData(true, "Ativado", "success", "", "success", "status")]
    [InlineData(false, "Desativado", "success", "<partial>", "warning", "status")]
    [InlineData(null, "Não identificado", "danger", "<failure>", "error", "alert")]
    public async Task Ad_mode_distinguishes_device_state_from_operation_outcome(
        bool? enabled, string state, string type, string error, string outcome, string role)
    {
        var html = await RenderAsync("Media/AdMode", new AdVideoManageViewModel
        {
            CustomVideoEnabled = enabled,
            ResultStatusType = type,
            ResultMessage = "<result>",
            ErrorMessage = error,
            StatusJson = enabled.HasValue ? "{}" : "",
            LastResponseJson = type == "success" ? "{}" : ""
        });
        Assert.Contains($"<strong>{state}</strong>", WebUtility.HtmlDecode(html));
        Assert.Contains($"data-outcome=\"{outcome}\"", html);
        Assert.Contains($"role=\"{role}\">&lt;result&gt;</div>", html);
        Assert.Equal(enabled.HasValue, html.Contains("id=\"media-admode-status-json\""));
        Assert.Equal(type == "success", html.Contains("id=\"media-admode-last-response\""));
        if (error.Length > 0)
            Assert.Contains(WebUtility.HtmlEncode(error), html);
    }

    [Theory]
    [InlineData("Create", false)]
    [InlineData("Create", true)]
    [InlineData("Edit", false)]
    [InlineData("Edit", true)]
    public async Task Config_forms_distinguish_blank_summary_from_encoded_input(string action, bool populated)
    {
        var html = await RenderAsync($"Config/{action}", new ConfigEditViewModel
        {
            Id = action == "Edit" ? 31 : null,
            Group = populated ? "<group>" : " ",
            Key = populated ? "<key>" : "",
            Value = populated ? "<value>" : " "
        });
        var summary = populated ? html : WebUtility.HtmlDecode(html);
        foreach (var marker in new[] { "<group>", "<key>", "<value>" })
            Assert.DoesNotContain(marker, html);
        Assert.Contains(populated ? "<strong>&lt;group&gt;</strong>" : "<strong>Não definido</strong>", summary);
        Assert.Contains(populated ? "<strong>&lt;key&gt;</strong>" : "<strong>Não definida</strong>", summary);
        if (action == "Create")
            Assert.Contains(populated ? "<strong>&lt;value&gt;</strong>" : "<strong>Não informado</strong>", summary);

        var form = SingleProtectedForm(html);
        Assert.Equal(action == "Edit", form.Contains("name=\"Id\""));
        if (action == "Edit")
            Assert.Contains("value=\"31\"", form);
        foreach (var field in new[] { "Group", "Key", "Value" })
        {
            Assert.Contains($"name=\"{field}\"", form);
            Assert.Contains($"data-valmsg-for=\"{field}\"", form);
            if (populated)
                Assert.Contains($"value=\"&lt;{field.ToLowerInvariant()}&gt;\"", form);
        }
    }

    [Fact]
    public async Task Config_list_and_read_only_details_encode_the_same_record()
    {
        var record = new ConfigViewModel { Id = 31, Group = "<group>", Key = "<key>", Value = "<value>" };
        var list = await RenderAsync("Config/Index", new ConfigListViewModel
        {
            Configs = [record],
            ErrorMessage = "<partial>"
        });
        var details = await RenderAsync("Config/Details", record);
        Assert.Contains("&lt;partial&gt;", list);
        Assert.DoesNotContain("<form ", details);
        foreach (var html in new[] { list, details })
        {
            Assert.Contains("&lt;group&gt;", html);
            Assert.Contains("&lt;key&gt;", html);
            Assert.Contains("&lt;value&gt;", html);
            Assert.DoesNotContain("<value>", html);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Config_response_panels_only_show_operations_with_results(bool read)
    {
        var official = await RenderAsync("Config/Official", new ConfigOfficialViewModel
        {
            GetResponseJson = read ? "[\"<read>\"]" : " ",
            SetResponseJson = read ? "" : "[\"<write>\"]",
            ErrorMessage = "<notice>"
        });
        Assert.Contains("&lt;notice&gt;", official);
        Assert.Contains(read ? "&lt;read&gt;" : "&lt;write&gt;", official);
        Assert.Equal(read, official.Contains("id=\"config-official-get\""));
        Assert.Equal(!read, official.Contains("id=\"config-official-set\""));
    }

    [Theory]
    [InlineData("tcp")]
    [InlineData("ping")]
    [InlineData("nslookup")]
    public async Task Diagnostics_show_only_the_selected_result(string operation)
    {
        var html = await RenderAsync("Config/Diagnostics", new ConfigDiagnosticsViewModel
        {
            ConnectionHost = "fixture.invalid",
            PingHost = "fixture.invalid",
            NslookupHost = "fixture.invalid",
            ConnectionResultJson = operation == "tcp" ? "{}" : "",
            PingResultJson = operation == "ping" ? "{}" : "",
            NslookupResultJson = operation == "nslookup" ? "{}" : "",
            ErrorMessage = "<notice>"
        });
        Assert.Contains("&lt;notice&gt;", html);
        foreach (var panel in new[] { "tcp", "ping", "nslookup" })
            Assert.Equal(operation == panel, html.Contains($"id=\"config-diagnostics-{panel}\""));
    }
}
