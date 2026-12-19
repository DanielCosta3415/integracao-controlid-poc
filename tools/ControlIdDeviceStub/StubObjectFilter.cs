using System.Text.Json.Nodes;

internal static class StubObjectFilter
{
    // Reads allow an empty predicate and null matches missing fields. Neither scopes a write.
    public static bool HasMutationScope(JsonNode? body) =>
        body is JsonObject request && StubContract.IsText(request["object"]) &&
        request["where"] is JsonObject { Count: 1 } where &&
        where[request["object"]!.GetValue<string>()] is JsonObject { Count: > 0 } conditions &&
        conditions.All(field => !string.IsNullOrWhiteSpace(field.Key) &&
            (field.Value is JsonValue || field.Value is JsonObject { Count: > 0 } operators &&
                operators.All(op => TryGetInt64(op.Value).HasValue && ResolveOperator(op.Key) != null)));

    public static bool Matches(JsonObject? item, JsonObject? where)
    {
        if (item == null)
            return false;

        if (where == null || where.Count == 0)
            return true;

        return where.All(property => MatchesCondition(item[property.Key], property.Value));
    }

    private static bool MatchesCondition(JsonNode? existing, JsonNode? requested)
    {
        if (requested is not JsonObject operators)
        {
            return string.Equals(
                existing?.ToJsonString() ?? string.Empty,
                requested?.ToJsonString() ?? string.Empty,
                StringComparison.Ordinal);
        }

        foreach (var operation in operators)
        {
            var existingNumber = TryGetInt64(existing);
            var requestedNumber = TryGetInt64(operation.Value);
            if (!existingNumber.HasValue || !requestedNumber.HasValue)
                return false;

            var compare = ResolveOperator(operation.Key);
            if (compare == null || !compare(existingNumber.Value, requestedNumber.Value))
                return false;
        }

        return true;
    }

    private static Func<long, long, bool>? ResolveOperator(string operation) => operation switch
    {
        ">" => static (left, right) => left > right,
        ">=" => static (left, right) => left >= right,
        "<" => static (left, right) => left < right,
        "<=" => static (left, right) => left <= right,
        "!=" or "<>" => static (left, right) => left != right,
        "=" or "==" => static (left, right) => left == right,
        _ => null
    };

    private static long? TryGetInt64(JsonNode? node)
    {
        return node switch
        {
            JsonValue value when value.TryGetValue<long>(out var int64Value) => int64Value,
            JsonValue value when value.TryGetValue<int>(out var int32Value) => int32Value,
            JsonValue value when value.TryGetValue<string>(out var text) && long.TryParse(text, out var parsed) => parsed,
            _ => null
        };
    }
}
