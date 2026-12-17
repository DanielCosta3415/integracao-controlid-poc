using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Services.ControlIDApi;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class ContractMetadataBoundaryTests
{
    private readonly OfficialApiDocumentationSeedCatalog _catalog = new();
    private readonly OfficialApiContractDocumentationService _service;

    public ContractMetadataBoundaryTests()
    {
        _service = new OfficialApiContractDocumentationService(
            _catalog,
            new OfficialApiQueryParameterStrategy(_catalog),
            new OfficialApiBodyParameterStrategy(_catalog));
    }

    [Fact]
    public void Build_PrefersSeededGuidanceAndFieldsOverConflictingSample()
    {
        var endpoint = new OfficialApiEndpointDefinition
        {
            Id = "execute-actions",
            BodyKind = "json",
            SamplePayload = """{"unrelated":42}"""
        };

        var contract = _service.Build(endpoint);
        var seed = _catalog.GetSeed(endpoint.Id);

        Assert.Equal(seed.RequestGuidance, contract.RequestGuidance);
        Assert.Equal(seed.ResponseGuidance, contract.ResponseGuidance);
        Assert.Contains(contract.BodyParameters, field =>
            field.Path == "actions[].action" && field.Depth == 1 && field.SourceLabel == "Especificado pela PoC");
        Assert.DoesNotContain(contract.BodyParameters, field => field.Path == "unrelated");
        Assert.Equal(endpoint.SamplePayload, contract.SamplePayload);
    }

    [Theory]
    [InlineData("BINARY", "device-request", "base64", "base64")]
    [InlineData("binary", "SERVER-CALLBACK", "base64", "callback")]
    [InlineData("multipart", "device-request", "multipart", "JSON")]
    [InlineData("custom", "device-request", "Confira o contrato", "JSON")]
    public void Build_UsesFallbackGuidanceWithoutParsingNonJsonBodies(
        string kind, string direction, string requestFragment, string responseFragment)
    {
        var contract = _service.Build(new OfficialApiEndpointDefinition
        {
            Id = "synthetic-upload",
            Direction = direction,
            BodyKind = kind,
            SamplePayload = """{"ignored":true}"""
        });

        Assert.Contains(requestFragment, contract.RequestGuidance);
        Assert.Contains(responseFragment, contract.ResponseGuidance);
        Assert.Empty(contract.BodyParameters);
    }

    [Fact]
    public void Build_PreservesExplicitSummaryAndTemplateWhileFlaggingInferredQueryFields()
    {
        var endpoint = new OfficialApiEndpointDefinition
        {
            Id = "synthetic-query",
            Summary = "Fallback",
            FunctionalDescription = "Synthetic operation",
            QueryTemplate = "limit=8",
            Notes = "limit=2",
            DeveloperGuidance = "LIMIT=2"
        };

        var contract = _service.Build(endpoint);

        Assert.Equal(endpoint.FunctionalDescription, contract.FunctionalSummary);
        Assert.Equal("limit=8", contract.QueryTemplate);
        Assert.Equal("2", Assert.Single(contract.QueryParameters).Example);
        Assert.StartsWith("Preencha a query", contract.QueryGuidance);
        Assert.Collection(contract.DeveloperTips,
            note => Assert.Equal(endpoint.Notes, note),
            warning => Assert.Contains("inferidos das observações", warning));
    }

    [Theory]
    [InlineData("  ", false)]
    [InlineData("{\"partial\":1,", true)]
    [InlineData("[]", true)]
    public void Build_DistinguishesBlankSamplesFromNonblankSamplesWithoutFields(string sample, bool expectsTip)
    {
        var contract = _service.Build(new OfficialApiEndpointDefinition
        {
            Id = "synthetic-json",
            BodyKind = "JSON",
            SamplePayload = sample
        });

        Assert.Empty(contract.BodyParameters);
        Assert.Equal(sample, contract.SamplePayload);
        if (expectsTip)
        {
            Assert.Contains("payload de exemplo", Assert.Single(contract.DeveloperTips));
        }
        else
        {
            Assert.Empty(contract.DeveloperTips);
        }
    }

    [Fact]
    public void BodyStrategy_TraversesOnlyFirstArrayElementAndKeepsEmptyAndScalarArraysAsLeaves()
    {
        var endpoint = new OfficialApiEndpointDefinition
        {
            BodyKind = "JSON",
            SamplePayload = """
                {
                  "empty": [],
                  "flags": [false, true],
                  "matrix": [[{"value": 1.5}]],
                  "rows": [{"id": 7, "ID": 9}, {"ignored": true}]
                }
                """
        };

        var fields = new OfficialApiBodyParameterStrategy(_catalog)
            .Build(endpoint, OfficialApiEndpointDocumentationSeed.Empty);

        Assert.Collection(fields,
            field => Assert.Equal(("empty", "array"), (field.Path, field.TypeLabel)),
            field => Assert.Equal(("flags", "array<boolean>"), (field.Path, field.TypeLabel)),
            field => Assert.Equal(("matrix", "[...]"), (field.Path, field.Example)),
            field => Assert.Equal(("matrix[][].value", 3, "1.5"), (field.Path, field.Depth, field.Example)),
            field => Assert.Equal(("rows", "array<object>"), (field.Path, field.TypeLabel)),
            field => Assert.Equal(("rows[].id", 2, "7"), (field.Path, field.Depth, field.Example)));
    }
}
