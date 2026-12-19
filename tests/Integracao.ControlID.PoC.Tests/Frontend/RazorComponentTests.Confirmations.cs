using Integracao.ControlID.PoC.ViewModels.AccessLogs;
using Integracao.ControlID.PoC.ViewModels.Catra;
using Integracao.ControlID.PoC.ViewModels.ChangeLogs;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    // Render only: the legacy log templates do not imply a registered delete endpoint.
    [Theory]
    [InlineData("AccessLogs", "DeleteConfirmed")]
    [InlineData("ChangeLogs", "DeleteConfirmed")]
    [InlineData("Catra", "Delete")]
    public async Task Confirmation_EncodesRecordAndRequiresProtectedPost(string controller, string action)
    {
        object record = controller switch
        {
            "AccessLogs" => new AccessLogDeleteViewModel { Id = 731, Info = "<fixture>" },
            "ChangeLogs" => new ChangeLogDeleteViewModel { Id = 731, TableName = "<fixture>", OperationType = "update" },
            "Catra" => new CatraEventViewModel { Id = 731, UserId = 722, DeviceId = 833 },
            _ => throw new ArgumentOutOfRangeException(nameof(controller))
        };
        var html = await RenderAsync($"{controller}/Delete", record);
        var form = Assert.Single(html.Split("<form ").Skip(1)).Split("</form>")[0];
        var attributes = form.Split('>')[0];
        Assert.Contains("method=\"post\"", attributes);
        Assert.Contains($"action=\"/{controller}/{action}/731\"", attributes);
        Assert.Equal(2, form.Split("name=\"__RequestVerificationToken\"").Length);
        Assert.Contains("type=\"submit\"", form);
        Assert.Contains("Cancelar", form);
        Assert.DoesNotContain("<fixture>", html);
        if (controller == "Catra")
        {
            Assert.Contains(">722<", html);
            Assert.Contains(">833<", html);
        }
        else
            Assert.Contains("&lt;fixture&gt;", html);
    }
}
