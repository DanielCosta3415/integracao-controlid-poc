using System.Net;
using Integracao.ControlID.PoC.ViewModels.AdvancedOfficial;
using Integracao.ControlID.PoC.ViewModels.RemoteActions;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    private const string DeviceReply = """{"message":"<fixture>"}""";

    private static void AssertDevicePanel(string html, string id)
    {
        Assert.Contains($"data-copy-target=\"{id}\"", html);
        Assert.Contains($"<pre id=\"{id}\"", html);
        Assert.Contains($"aria-labelledby=\"{id}-summary\">{WebUtility.HtmlEncode(DeviceReply)}</pre>", html);
        Assert.DoesNotContain("<fixture>", html);
    }

    [Theory]
    [InlineData("get-list", "")]
    [InlineData("test", "warning")]
    [InlineData("set-list", "success")]
    public async Task Facial_enrollment_only_exposes_the_returned_operation(string operation, string status)
    {
        var html = await RenderAsync("AdvancedOfficial/FacialEnroll", new FacialEnrollViewModel
        {
            UserIdsCsv = "41,42",
            MatchDuplicates = true,
            GetListResponseJson = operation == "get-list" ? DeviceReply : " ",
            TestResponseJson = operation == "test" ? DeviceReply : " ",
            SetListResponseJson = operation == "set-list" ? DeviceReply : " ",
            ResultMessage = "<reported>",
            ResultStatusType = status
        });

        Assert.Contains("<strong>41,42</strong>", html);
        Assert.Contains("Rejeitar duplicadas</span><strong>Sim</strong>", html);
        Assert.Contains($"alert-{(status == "" ? "info" : status)}\">&lt;reported&gt;", html);
        AssertDevicePanel(html, $"advanced-facial-{operation}-response");
        Assert.Single(html.Split("<pre ", StringSplitOptions.None).Skip(1));
    }

    [Fact]
    public async Task Facial_enrollment_error_preserves_separate_single_and_batch_uploads()
    {
        var html = await RenderAsync("AdvancedOfficial/FacialEnroll", new FacialEnrollViewModel
        {
            UserIdsCsv = " ",
            ErrorMessage = "<invalid-batch>"
        });
        Assert.Contains("alert-danger\">&lt;invalid-batch&gt;", html);
        Assert.DoesNotContain("advanced-facial-", html);
        var summary = WebUtility.HtmlDecode(html);
        Assert.Contains("<strong>Não informados</strong>", summary);
        Assert.Contains("Rejeitar duplicadas</span><strong>Não</strong>", summary);

        var forms = html.Split("<form ", StringSplitOptions.None).Skip(1)
            .Select(fragment => fragment.Split("</form>")[0]).ToArray();
        Assert.All(forms, form =>
        {
            Assert.Contains("method=\"post\"", form);
            Assert.Contains("__RequestVerificationToken", form);
        });
        Assert.Collection(forms,
            query =>
            {
                Assert.Contains("id=\"getListUserIdsCsv\"", query);
                Assert.DoesNotContain("type=\"file\"", query);
            },
            single =>
            {
                Assert.Contains("multipart/form-data", single);
                Assert.Contains("name=\"TestFile\"", single);
                Assert.DoesNotContain(" multiple", single);
            },
            batch =>
            {
                Assert.Contains("multipart/form-data", batch);
                Assert.Contains("id=\"batchUserIdsCsv\"", batch);
                Assert.Contains("name=\"BatchFiles\"", batch);
                Assert.Contains(" multiple", batch);
                Assert.Contains("data-max-files=\"20\"", batch);
                Assert.Contains("data-max-total-bytes=\"20971520\"", batch);
                Assert.Contains("aria-describedby=\"batchFilesLimits batchFilesOrder\"", batch);
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_command_summarizes_inputs_and_posts_with_antiforgery(bool supplied)
    {
        var html = await RenderAsync("RemoteActions/Execute", supplied
            ? new RemoteActionExecuteViewModel { Action = "door", Door = 3, Message = "<notice>" }
            : new RemoteActionExecuteViewModel());
        var summary = WebUtility.HtmlDecode(html);
        Assert.Contains(supplied ? "Ação</span><strong>door" : "Ação</span><strong>Não definida", summary);
        Assert.Contains(supplied ? "Porta</span><strong>3" : "Porta</span><strong>Não definida", summary);
        Assert.Contains(supplied ? "<strong>&lt;notice&gt;</strong>" : "<strong>Sem mensagem</strong>", html);
        Assert.DoesNotContain("<notice>", html);
        var form = Assert.Single(html.Split("<form ").Skip(1)).Split("</form>")[0];
        Assert.Contains("method=\"post\"", form.Split('>')[0]);
        Assert.Contains("name=\"__RequestVerificationToken\"", form);
        foreach (var field in new[] { "Action", "Door", "Message" })
            Assert.Contains($"name=\"{field}\"", form);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_history_and_details_distinguish_missing_results_from_device_text(bool reported)
    {
        var action = new RemoteActionViewModel
        {
            Action = "door",
            DisplayName = "<command>",
            Parameters = reported ? "door=3" : " ",
            Result = reported ? "<accepted>" : " "
        };
        var list = await RenderAsync("RemoteActions/Index", new RemoteActionListViewModel { Actions = [action] });
        var detail = await RenderAsync("RemoteActions/Details", action);
        foreach (var html in new[] { list, detail })
        {
            Assert.Contains("&lt;command&gt;", html);
            Assert.DoesNotContain("<accepted>", html);
        }
        if (reported)
        {
            Assert.Contains("<td>door=3</td>", list);
            Assert.Contains("<td>&lt;accepted&gt;</td>", list);
            Assert.Contains("<strong>&lt;accepted&gt;</strong>", detail);
        }
        else
        {
            Assert.Matches(@"<td>-</td>\s*<td>-</td>", list);
            Assert.Contains("<strong>Não informado</strong>", WebUtility.HtmlDecode(detail));
        }
    }

    [Fact]
    public async Task Empty_remote_history_keeps_the_error_visible()
    {
        var html = await RenderAsync("RemoteActions/Index", new RemoteActionListViewModel { ErrorMessage = "<unavailable>" });
        Assert.Contains("alert-danger\">&lt;unavailable&gt;", html);
        Assert.Contains("Nenhuma ação remota registrada.", WebUtility.HtmlDecode(html));
    }

    [Theory]
    [InlineData(true, "success")]
    [InlineData(false, " ")]
    public async Task Remote_forms_keep_enrollment_options_and_image_indicator_distinct(bool save, string status)
    {
        var enroll = await RenderAsync("RemoteActions/Enroll", new RemoteEnrollViewModel
        {
            UserId = save ? 42 : 0,
            Save = save,
            Sync = !save,
            ResultMessage = "fixture-result",
            ResultStatusType = status,
            ResponseJson = DeviceReply
        });
        var authorization = await RenderAsync("RemoteActions/Authorization", new RemoteAuthorizationViewModel
        {
            UserImage = save,
            ResultMessage = "fixture-result",
            ResultStatusType = status,
            ResponseJson = DeviceReply
        });
        var summary = WebUtility.HtmlDecode(enroll);
        Assert.Contains(save ? "Usuário</span><strong>42" : "Usuário</span><strong>Não informado", summary);
        Assert.Contains(save ? "Salvar</span><strong>Sim" : "Salvar</span><strong>Não", summary);
        Assert.Contains(save ? "Sincronizar</span><strong>Não" : "Sincronizar</span><strong>Sim", summary);
        Assert.Contains(save ? "Enviar indicador" : "Sem indicador", authorization);
        AssertDevicePanel(enroll, "remote-enroll-response");
        AssertDevicePanel(authorization, "remote-authorization-response");
        foreach (var html in new[] { enroll, authorization })
        {
            Assert.Contains(save ? "alert-success" : "alert-info", html);
            Assert.Contains(save ? "app-chip--success" : "Retorno técnico", WebUtility.HtmlDecode(html));
            Assert.Contains("fixture-result", html);
        }
    }

    [Fact]
    public async Task Device_form_errors_are_encoded_without_an_empty_response_panel()
    {
        const string error = "<device-error>";
        foreach (var (path, model) in new (string, object)[]
        {
            ("RemoteActions/Enroll", new RemoteEnrollViewModel { ErrorMessage = error }),
            ("RemoteActions/Authorization", new RemoteAuthorizationViewModel { ErrorMessage = error }),
            ("AdvancedOfficial/CameraCapture", new CameraCaptureViewModel { ErrorMessage = error }),
            ("AdvancedOfficial/ExportObjects", new ExportObjectsViewModel { ErrorMessage = error }),
            ("AdvancedOfficial/RemoteLedControl", new RemoteLedControlViewModel { ErrorMessage = error }),
            ("AdvancedOfficial/NetworkInterlock", new NetworkInterlockViewModel { ErrorMessage = error })
        })
        {
            var html = await RenderAsync(path, model);
            Assert.Contains("alert-danger\">&lt;device-error&gt;", html);
            Assert.DoesNotContain(error, html);
            Assert.DoesNotContain("class=\"raw-panel\"", html);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Advanced_results_preserve_preview_configuration_and_status_fallbacks(bool configured)
    {
        var status = configured ? "warning" : "";
        var camera = await RenderAsync("AdvancedOfficial/CameraCapture", new CameraCaptureViewModel
        {
            ImageContentType = "image/jpeg",
            Base64Image = configured ? "AQID" : " ",
            ResultStatusType = status,
            ResultMessage = "fixture-result",
            ResponseJson = DeviceReply
        });
        var export = await RenderAsync("AdvancedOfficial/ExportObjects", new ExportObjectsViewModel
        {
            ObjectName = configured ? "users" : " ",
            ResultStatusType = status,
            ResultMessage = "fixture-result",
            ResponseJson = DeviceReply
        });
        var led = await RenderAsync("AdvancedOfficial/RemoteLedControl", new RemoteLedControlViewModel
        {
            Color = configured ? "4278255360" : " ",
            ResultStatusType = status,
            ResultMessage = "fixture-result",
            ResponseJson = DeviceReply
        });
        var interlock = await RenderAsync("AdvancedOfficial/NetworkInterlock", new NetworkInterlockViewModel
        {
            InterlockEnabled = configured,
            ApiBypassEnabled = !configured,
            RexBypassEnabled = configured,
            ResultStatusType = status,
            ResultMessage = "fixture-result",
            ResponseJson = DeviceReply
        });
        if (configured)
            Assert.Contains("src=\"data:image/jpeg;base64,AQID\"", camera);
        else
            Assert.DoesNotContain("src=\"data:", camera);
        Assert.Contains(configured ? "<strong>users</strong>" : "<strong>Não informado</strong>", WebUtility.HtmlDecode(export));
        Assert.Contains(configured ? "<strong>4278255360</strong>" : "<strong>Não definida</strong>", WebUtility.HtmlDecode(led));
        Assert.Contains(configured ? "Intertravamento</span><strong>Ativo" : "Intertravamento</span><strong>Desativado", interlock);
        Assert.Contains(configured ? "Bypass da API</span><strong>Desativado" : "Bypass da API</span><strong>Ativo", interlock);
        Assert.Contains(configured ? "Bypass de REX</span><strong>Ativo" : "Bypass de REX</span><strong>Desativado", interlock);
        AssertDevicePanel(camera, "advanced-camera-capture-response");
        AssertDevicePanel(export, "advanced-export-objects-response");
        AssertDevicePanel(led, "advanced-remote-led-response");
        AssertDevicePanel(interlock, "advanced-network-interlock-response");
        foreach (var html in new[] { camera, export, led, interlock })
        {
            Assert.Contains(configured ? "alert-warning" : "alert-info", html);
            Assert.Contains(configured ? "app-chip--warning" : "Retorno técnico", WebUtility.HtmlDecode(html));
            Assert.Contains("fixture-result", html);
        }
    }
}
