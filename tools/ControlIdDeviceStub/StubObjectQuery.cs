using System.Text.Json.Nodes;

internal static class StubObjectQuery
{
    public static bool IsValidOrder(JsonArray order) =>
        order.All(StubContract.IsText) && ParseOrder(order).Count > 0 &&
        !IsDirection(order[^1]!.GetValue<string>());

    public static IEnumerable<JsonObject> Order(IEnumerable<JsonObject> rows, JsonArray? order)
    {
        if (order == null || !IsValidOrder(order))
            return rows;

        var keys = ParseOrder(order);
        IOrderedEnumerable<JsonObject>? sorted = null;
        foreach (var (field, descending) in keys)
        {
            Func<JsonObject, JsonNode?> key = row => row[field];
            sorted = sorted == null
                ? (descending ? rows.OrderByDescending(key, KeyComparer) : rows.OrderBy(key, KeyComparer))
                : (descending ? sorted.ThenByDescending(key, KeyComparer) : sorted.ThenBy(key, KeyComparer));
        }

        // Numeric IDs make ties repeatable even when the fixture arrives out of order.
        return keys.Any(key => key.Field == "id") ? sorted! : sorted!.ThenBy(row => row["id"], KeyComparer);
    }

    public static JsonObject Project(JsonObject row, JsonArray? fields)
    {
        if (fields == null || !fields.All(StubContract.IsText))
            return (JsonObject)row.DeepClone();

        var projected = new JsonObject();
        foreach (var field in fields.Select(node => node!.GetValue<string>()))
        {
            if (row.TryGetPropertyValue(field, out var value))
                projected[field] = value?.DeepClone();
        }

        return projected;
    }

    private static List<(string Field, bool Descending)> ParseOrder(JsonArray order)
    {
        var result = new List<(string, bool)>();
        var descending = false;
        foreach (var node in order)
        {
            var token = node!.GetValue<string>();
            if (IsDirection(token))
                descending = token == "descending";
            else
                result.Add((token, descending));
        }

        return result;
    }

    private static bool IsDirection(string token) => token is "ascending" or "descending";

    private static readonly IComparer<JsonNode?> KeyComparer = Comparer<JsonNode?>.Create((left, right) =>
    {
        if (left == null || right == null)
            return (left != null).CompareTo(right != null);

        var leftNumber = ReadNumber(left);
        var rightNumber = ReadNumber(right);
        if (leftNumber.HasValue && rightNumber.HasValue)
            return leftNumber.Value.CompareTo(rightNumber.Value);
        if (leftNumber.HasValue != rightNumber.HasValue)
            return leftNumber.HasValue ? -1 : 1;

        return StringComparer.Ordinal.Compare(left.ToJsonString(), right.ToJsonString());
    });

    private static long? ReadNumber(JsonNode node) =>
        node is JsonValue value && value.TryGetValue<long>(out var longValue) ? longValue :
        node is JsonValue intNode && intNode.TryGetValue<int>(out var intValue) ? intValue : null;
}
