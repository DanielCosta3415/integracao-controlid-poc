using System.Net.Http;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.ControlIDApi;

namespace Integracao.ControlID.PoC.Tests.Helpers;

public class SecurityTextHelperTests
{
    [Fact]
    public void DisposedObject_DoesNotExposeInternalObjectName()
    {
        const string detail = "internal-fixture";
        var failure = new ObjectDisposedException(detail);
        var message = SecurityTextHelper.BuildSafeUserMessage("Logout", failure);
        Assert.StartsWith("Logout:", message);
        Assert.DoesNotContain(detail, message);
    }

    [Fact]
    public void BuildSafeUserMessage_HidesUnexpectedInfrastructureDetails()
    {
        var message = SecurityTextHelper.BuildSafeUserMessage("Erro ao autenticar", new HttpRequestException("socket failure"));

        Assert.Equal("Erro ao autenticar: falha de comunicação com o equipamento.", message);
    }

    [Fact]
    public void BuildApiFailureMessage_OmitsRawResponseBody()
    {
        var result = new OfficialApiInvocationResult
        {
            StatusCode = 500,
            ResponseBody = "Falha interna com dado sensivel"
        };

        var message = SecurityTextHelper.BuildApiFailureMessage(result, "Erro ao consultar endpoint");

        Assert.Equal("Erro ao consultar endpoint (status HTTP 500; corpo de resposta omitido por segurança).", message);
        Assert.DoesNotContain("dado sensivel", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MaskSensitiveValue_PreservesOnlyTheEdges()
    {
        var masked = SecurityTextHelper.MaskSensitiveValue("0123456789abcdef", prefix: 3, suffix: 2);

        Assert.Equal("012...ef", masked);
    }

    [Fact]
    public void NormalizeForDisplay_RepairsCommonEncodingArtifacts()
    {
        var message = SecurityTextHelper.NormalizeForDisplay("Ã‰ necessÃ¡rio conectar-se e autenticar com um equipamento Control iD.");

        Assert.Equal("É necessário conectar-se e autenticar com um equipamento Control iD.", message);
    }

    [Theory]
    [InlineData("AÇÃO E CÂMERA", "AÇÃO E CÂMERA")]
    [InlineData("IRMÃ\u00A0MAIS", "IRMÃ\u00A0MAIS")]
    [InlineData("Acesso \u00C3\u00A0 sala", "Acesso à sala")]
    [InlineData("MARACUJÁ / MANHÃ", "MARACUJÁ / MANHÃ")]
    [InlineData("Â", "Â")]
    [InlineData("Ângulo de VISÃO", "Ângulo de VISÃO")]
    [InlineData("CÂMERA: a\u00C3\u00B1o / 東京", "CÂMERA: año / 東京")]
    [InlineData("N\u00C3\u0083O / \u00C3\u0082ngulo", "NÃO / Ângulo")]
    [InlineData("1\u00C2\u00BA / 2\u00C2\u00AA", "1º / 2ª")]
    public void Display_repairs_only_legacy_pairs_and_preserves_valid_text(string input, string expected)
    {
        var actual = SecurityTextHelper.NormalizeForDisplay(input);
        Assert.Equal(expected, actual);
        Assert.Equal(actual, SecurityTextHelper.NormalizeForDisplay(actual));
    }
}
