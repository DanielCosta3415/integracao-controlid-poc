using System.Text.Json.Nodes;

internal static class StubContract
{
    // Bounded fixture contract, based on the local catalog, not a firmware allowlist.
    private static readonly IReadOnlyDictionary<string, (string Method, bool Json)> Routes =
        new Dictionary<string, (string, bool)>(StringComparer.Ordinal)
        {
            ["/login.fcgi"] = ("POST", true),
            ["/logout.fcgi"] = ("POST", false),
            ["/session_is_valid.fcgi"] = ("POST", false),
            ["/system_information.fcgi"] = ("POST", false),
            ["/load_objects.fcgi"] = ("POST", true),
            ["/create_objects.fcgi"] = ("POST", true),
            ["/export_objects.fcgi"] = ("POST", true),
            ["/door_state.fcgi"] = ("POST", true),
            ["/get_catra_info.fcgi"] = ("GET", false),
            ["/gpio_state.fcgi"] = ("POST", true)
        };

    internal static string MetricLabel(string path) => Routes.ContainsKey(path) ? path : "/other";

    public static IResult? CheckRoute(HttpRequest request, string path)
    {
        if (!Routes.TryGetValue(path, out var contract))
            return Error(404, "unknown_route", "Rota fora do contrato sintetico estrito.");

        if (!string.Equals(request.Method, contract.Method, StringComparison.Ordinal))
        {
            request.HttpContext.Response.Headers.Allow = contract.Method;
            return Error(405, "invalid_method", "Metodo fora do contrato sintetico.");
        }

        return null;
    }

    public static IResult? CheckBody(HttpRequest request, string path, JsonNode? body)
    {
        if (!Routes[path].Json)
            return body == null ? null : Error(400, "unexpected_body", "A rota nao aceita corpo.");
        if (body == null)
            return Error(400, "missing_body", "Esperado um objeto JSON.");
        if (!request.HasJsonContentType())
            return Error(415, "invalid_media_type", "Esperado Content-Type JSON.");

        var valid = path switch
        {
            "/login.fcgi" => IsText(body["login"]) && IsText(body["password"]),
            "/load_objects.fcgi" => IsText(body["object"]) &&
                (body["fields"] == null || body["fields"] is JsonArray fields && fields.All(IsText)) &&
                (body["order"] == null || body["order"] is JsonArray order && StubObjectQuery.IsValidOrder(order)) &&
                (body["where"] == null || body["where"] is JsonObject where &&
                    where.All(static item => item.Value is JsonObject)) &&
                (body["offset"] == null || IsInteger(body["offset"], 0, 1_000_000)) &&
                (body["limit"] == null || IsInteger(body["limit"], 1, 10_000)),
            "/create_objects.fcgi" => IsText(body["object"]) &&
                body["values"] is JsonArray values && values.Count > 0 && values.All(static value => value is JsonObject),
            "/export_objects.fcgi" => IsText(body["object"]),
            "/gpio_state.fcgi" => IsInteger(body["gpio"], 1, int.MaxValue),
            _ => true
        };

        return valid ? null : Error(400, "invalid_body", "Campos ausentes ou invalidos para a fixture.");
    }

    public static IResult Error(int status, string code, string message) =>
        Results.Json(new { code, error = message }, statusCode: status);

    internal static bool IsText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text);

    private static bool IsInteger(JsonNode? node, int min, int max) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) && number >= min && number <= max;
}
