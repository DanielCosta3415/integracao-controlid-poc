using System.Text.Json;
using Integracao.ControlID.PoC.Services.ProductSpecific;

namespace Integracao.ControlID.PoC.Tests.Services.ProductSpecific;

public class ProductSpecificJsonReaderTests
{
    private readonly ProductSpecificJsonReader _reader = new();

    [Fact]
    public void Configuration_distinguishes_missing_fields_from_explicit_null_and_decodes_strings()
    {
        using var document = JsonDocument.Parse("""{"section":{"empty":null,"flag":"TrUe","text":"a\nb"},"enabled":"1"}""");
        var root = document.RootElement;
        Assert.Equal("default", _reader.GetConfigString(root, "section", "absent", "default"));
        Assert.Empty(_reader.GetConfigString(root, "section", "empty", "default"));
        Assert.Equal("a\nb", _reader.GetConfigString(root, "section", "text"));
        Assert.True(_reader.GetConfigBool(root, "section", "flag"));
        Assert.True(_reader.GetRootBool(root, "enabled"));
    }

    [Fact]
    public void GetConfigBool_InterpretsEquipmentFriendlyFlags()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "pjsip": {
                "enabled": "1"
              }
            }
            """);

        var value = _reader.GetConfigBool(document.RootElement, "pjsip", "enabled");

        Assert.True(value);
    }

    [Fact]
    public void GetRootInt_ReturnsFallback_WhenValueIsMissing()
    {
        using var document = JsonDocument.Parse("{}");

        var value = _reader.GetRootInt(document.RootElement, "status", 42);

        Assert.Equal(42, value);
    }
}
