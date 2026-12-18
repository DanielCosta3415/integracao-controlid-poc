using System.Net;
using Integracao.ControlID.PoC.ViewModels.OfficialApi;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Invocation_OnlyOffersDeviceRequestsAndNeverEchoesSession(bool callback, bool requiresSession)
    {
        var model = new OfficialApiInvokeViewModel
        {
            EndpointId = "fixture",
            Endpoint = new()
            {
                Id = "fixture",
                Direction = callback ? "server-callback" : "device-request",
                Invokable = !callback,
                RequiresSession = requiresSession,
                Notes = callback ? "fixture-note" : ""
            },
            SessionString = "server-side-fixture"
        };
        var html = await RenderAsync("OfficialApi/Invoke", model, (data, _) =>
            data.ModelState.SetModelValue(nameof(model.SessionString), "posted-fixture", "posted-fixture"));

        Assert.DoesNotContain("server-side-fixture", html);
        Assert.DoesNotContain("posted-fixture", html);
        Assert.DoesNotContain("SessionString", html);
        Assert.Equal(!callback, html.Contains("<form "));
        Assert.Equal(!callback, html.Contains("__RequestVerificationToken"));
        Assert.Equal(requiresSession, WebUtility.HtmlDecode(html).Contains("sessão ativa mantida no servidor"));
        if (callback)
        {
            Assert.Contains("fixture-note", html);
            Assert.Contains("rota de callback", html);
        }
    }

    [Theory]
    [InlineData(0, "0 bytes")]
    [InlineData(1, "1 byte")]
    [InlineData(2, "2 bytes")]
    public async Task BinaryInvocation_ShowsOnlySizeAndFormat(int length, string expected)
    {
        var model = new OfficialApiInvokeViewModel
        {
            Endpoint = new() { RequiresSession = true },
            Result = new()
            {
                Success = true,
                StatusCode = 200,
                ResponseBodyIsBase64 = true,
                ResponseBody = "hidden-binary-fixture",
                ResponseBodyLength = length
            }
        };

        var html = WebUtility.HtmlDecode(await RenderAsync("OfficialApi/Invoke", model));
        Assert.Contains("data-invocation-success=\"true\"", html);
        Assert.Contains("<strong>binário</strong>", html);
        Assert.Contains($">Tamanho: {expected}</pre>", html);
        Assert.DoesNotContain("hidden-binary-fixture", html);
    }

    [Fact]
    public async Task FailedInvocation_EncodesBothMessageAndTextResponse()
    {
        var html = await RenderAsync("OfficialApi/Invoke", new OfficialApiInvokeViewModel
        {
            Endpoint = new(),
            ErrorMessage = "<failure>",
            Result = new() { StatusCode = 503, ResponseBody = "<device>" }
        });

        Assert.Contains("data-invocation-success=\"false\"", html);
        Assert.Contains("<strong>503</strong>", html);
        Assert.Contains("&lt;failure&gt;", html);
        Assert.Contains("&lt;device&gt;", html);
        Assert.DoesNotContain("<device>", html);
    }
}
