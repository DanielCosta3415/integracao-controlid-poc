extern alias ControlIdDeviceStub;

using System.Text.Json.Nodes;
using StubObjectFilter = ControlIdDeviceStub::StubObjectFilter;
using StubObjectQuery = ControlIdDeviceStub::StubObjectQuery;

namespace Integracao.ControlID.PoC.Tests.Tools;

public sealed class StubObjectQueryCoverageTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("""["ascending"]""")]
    [InlineData("""["id","descending"]""")]
    [InlineData("""["id"," "]""")]
    [InlineData("""["id",null]""")]
    [InlineData("""["id",7]""")]
    public void Invalid_or_absent_order_preserves_input_sequence(string? json)
    {
        var rows = new[] { new JsonObject { ["id"] = 9 }, new JsonObject { ["id"] = 1 } };
        var order = json == null ? null : JsonNode.Parse(json)!.AsArray();

        if (order != null)
            Assert.False(StubObjectQuery.IsValidOrder(order));

        Assert.Equal(new[] { 9, 1 }, StubObjectQuery.Order(rows, order).Select(row => row["id"]!.GetValue<int>()));
    }

    [Theory]
    [InlineData("""["key"]""", "6,7,2,10,5,1,3,4")]
    [InlineData("""["descending","key"]""", "4,3,1,5,2,10,6,7")]
    [InlineData("""["key","descending","id"]""", "7,6,10,2,5,1,3,4")]
    public void Order_distinguishes_null_numbers_and_ordinal_text_with_numeric_ties(string json, string expected)
    {
        JsonObject[] rows =
        [
            new() { ["id"] = 4, ["key"] = "a" },
            new() { ["id"] = 10, ["key"] = 2L },
            new() { ["id"] = 7 },
            new() { ["id"] = 5, ["key"] = 12 },
            new() { ["id"] = 3, ["key"] = "Z" },
            new() { ["id"] = 2, ["key"] = 2 },
            new() { ["id"] = 1, ["key"] = "10" },
            new() { ["id"] = 6, ["key"] = null }
        ];
        var order = JsonNode.Parse(json)!.AsArray();

        Assert.True(StubObjectQuery.IsValidOrder(order));
        var sorted = StubObjectQuery.Order(rows, order);
        Assert.Equal(expected, string.Join(",", sorted.Select(row => row["id"]!.GetValue<int>())));
    }

    [Fact]
    public void Direction_persists_across_keys_until_explicitly_changed()
    {
        var rows = JsonNode.Parse("""
            [{"id":1,"a":1,"b":9},{"id":8,"a":2,"b":2},
             {"id":4,"a":2,"b":1},{"id":3,"a":2,"b":2}]
            """)!.AsArray().OfType<JsonObject>();
        var order = new JsonArray("descending", "a", "b", "ascending", "id");

        var sorted = StubObjectQuery.Order(rows, order);

        Assert.Equal(new[] { 3, 8, 4, 1 }, sorted.Select(row => row["id"]!.GetValue<int>()));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("""["data",false]""", true)]
    [InlineData("""["data","empty","absent"]""", false)]
    public void Projection_detaches_nested_values_and_preserves_explicit_null(string? json, bool full)
    {
        var row = JsonNode.Parse("""{"id":9,"data":{"n":1},"empty":null}""")!.AsObject();
        var fields = json == null ? null : JsonNode.Parse(json)!.AsArray();

        var copy = StubObjectQuery.Project(row, fields);

        Assert.Equal(full, copy.ContainsKey("id"));
        Assert.False(copy.ContainsKey("absent"));
        Assert.True(copy.ContainsKey("empty"));
        Assert.Null(copy["empty"]);
        Assert.Equal(1, copy["data"]!["n"]!.GetValue<int>());
        copy["data"]!["n"] = 2;
        Assert.Equal(1, row["data"]!["n"]!.GetValue<int>());
        Assert.Empty(StubObjectQuery.Project(row, new JsonArray()));
    }

    [Theory]
    [InlineData(">", 4, true)]
    [InlineData(">", 5, false)]
    [InlineData(">=", 5, true)]
    [InlineData(">=", 6, false)]
    [InlineData("<", 6, true)]
    [InlineData("<", 5, false)]
    [InlineData("<=", 5, true)]
    [InlineData("<=", 4, false)]
    [InlineData("!=", 5, false)]
    [InlineData("<>", 4, true)]
    [InlineData("=", 5, true)]
    [InlineData("==", 6, false)]
    [InlineData("~", 5, false)]
    public void Numeric_operators_compare_numeric_strings_at_boundaries(string operation, int bound, bool expected)
    {
        var row = new JsonObject { ["n"] = "5" };
        var where = new JsonObject { ["n"] = new JsonObject { [operation] = bound } };

        Assert.Equal(expected, StubObjectFilter.Matches(row, where));
    }

    [Fact]
    public void Filter_requires_a_row_and_all_conditions_with_valid_operands()
    {
        var row = new JsonObject { ["n"] = 5L, ["label"] = "five" };

        Assert.False(StubObjectFilter.Matches(null, null));
        Assert.True(StubObjectFilter.Matches(row, null));
        Assert.True(StubObjectFilter.Matches(row, new JsonObject()));
        Assert.False(StubObjectFilter.Matches(row, new JsonObject { ["n"] = "5" }));
        Assert.False(StubObjectFilter.Matches(row, JsonNode.Parse("""{"n":{">":0,"<":5}}""")!.AsObject()));
        Assert.False(StubObjectFilter.Matches(row, JsonNode.Parse("""{"n":{">":"x"}}""")!.AsObject()));
        Assert.False(StubObjectFilter.Matches(row, JsonNode.Parse("""{"label":{"=":5}}""")!.AsObject()));
        Assert.False(StubObjectFilter.Matches(row, JsonNode.Parse("""{"n":5,"missing":1}""")!.AsObject()));
    }
}
