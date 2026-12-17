using System.Text.Json;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.ProductSpecific;
using Integracao.ControlID.PoC.ViewModels.ProductSpecific;
using Documentation = Integracao.ControlID.PoC.Services.ControlIDApi.OfficialApiParameterDocumentationUtilities;

namespace Integracao.ControlID.PoC.Tests.Helpers;

public class PresentationBoundaryTests
{
    [Theory]
    [InlineData(ProductSpecificSections.Upgrades, "Resposta dos upgrades", "licença")]
    [InlineData(ProductSpecificSections.Facial, "Resposta das configurações faciais", "reconhecimento facial")]
    [InlineData(ProductSpecificSections.Qr, "Resposta do QR Code e TOTP", "legado")]
    [InlineData(ProductSpecificSections.Power, "Resposta de energia e screenshot", "display")]
    [InlineData(ProductSpecificSections.Streaming, "Resposta do streaming", "RTSP")]
    [InlineData(ProductSpecificSections.Sip, "Resposta do intercom SIP", "chamada")]
    [InlineData(ProductSpecificSections.SipAudio, "Resposta do toque personalizado do SIP", "toque SIP")]
    [InlineData(ProductSpecificSections.AccessAudio, "Resposta dos áudios de eventos", "iDFace")]
    [InlineData(ProductSpecificSections.Signals, "Resposta dos sinais configuráveis", "LEDs")]
    [InlineData("unknown", "Última resposta oficial", "última operação")]
    [InlineData(null, "Última resposta oficial", "última operação")]
    public void BuildResponsePanel_UsesSectionCopyAndNeutralBadgeForBlankStatus(
        string? section, string title, string descriptionFragment)
    {
        var panel = ProductSpecificPresentationHelper.BuildResponsePanel(new ProductSpecificViewModel
        {
            ActiveSection = section!,
            ResponseJson = "{}",
            ResultStatusType = " \t"
        });

        Assert.NotNull(panel);
        Assert.Equal(title, panel.Title);
        Assert.Contains(descriptionFragment, panel.Description);
        Assert.Equal("Retorno técnico", panel.BadgeText);
        Assert.Equal("neutral", panel.BadgeTone);
    }

    [Theory]
    [InlineData(true, "Especificado pela PoC")]
    [InlineData(false, "Inferido do exemplo")]
    public void ToDoc_ReportsNestedPathDepthAndSource(bool isExplicit, string source)
    {
        var seed = new OfficialApiParameterSeed("options.display.level", "integer", "optional", "Level", "2", isExplicit);

        var doc = Documentation.ToDoc(seed);

        Assert.Equal(seed.Path, doc.Path);
        Assert.Equal(2, doc.Depth);
        Assert.Equal(source, doc.SourceLabel);
        Assert.Equal(seed.Example, doc.Example);
    }

    [Theory]
    [InlineData("\"a\\nb\"", "string", "a\nb")]
    [InlineData("42", "integer", "42")]
    [InlineData("-2.50", "decimal", "-2.50")]
    [InlineData("true", "boolean", "true")]
    [InlineData("false", "boolean", "false")]
    [InlineData("null", "null", "null")]
    public void ScalarDocumentation_DecodesStringsAndPreservesLiteralExamples(
        string json, string type, string example)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(type, Documentation.InferElementType(document.RootElement));
        Assert.Equal(example, Documentation.BuildExample(document.RootElement));
    }

    [Theory]
    [InlineData("{\"level\": 2}", "object")]
    [InlineData("[{}]", "array<object>")]
    [InlineData("[\"sample\", 2]", "array<string>")]
    [InlineData("[2.50]", "array<number>")]
    [InlineData("[true]", "array<boolean>")]
    [InlineData("[false]", "array<boolean>")]
    [InlineData("[]", "array")]
    [InlineData("[null, 2]", "array")]
    [InlineData("[[2]]", "array")]
    public void ContainerDocumentation_UsesFirstArrayItemAndPreservesRawJson(string json, string type)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(type, Documentation.InferElementType(document.RootElement));
        Assert.Equal(json, Documentation.BuildExample(document.RootElement));
    }

    [Fact]
    public void InferElementType_DistinguishesUndefinedFromJsonNull()
    {
        Assert.Equal("json", Documentation.InferElementType(default));
    }

    [Theory]
    [InlineData("False", "boolean")]
    [InlineData("-42", "integer")]
    [InlineData("1..10", "integer")]
    [InlineData("1.5", "string")]
    [InlineData("optional", "string")]
    public void InferType_ClassifiesTextExamplesAndIntegerRanges(string example, string type)
    {
        Assert.Equal(type, Documentation.InferType(example));
    }
}
