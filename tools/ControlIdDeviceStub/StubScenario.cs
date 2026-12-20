using System.Text;

internal sealed record StubScenario(string Name, int DelayMs, string Endpoint, int ResponseBytes)
{
    public const int DefaultOversizedResponseBytes = 17 * 1024 * 1024;

    private static readonly string[] SpecialNames = ["normal", "slow", "timeout", "session-expired", "session-response-drop"];

    public static StubScenario Normal { get; } = new("normal", 0, string.Empty, DefaultOversizedResponseBytes);
    public static IReadOnlyCollection<string> Names => SpecialNames.Concat(StubScenarioResponder.Responses.Keys)
        .Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public bool AppliesTo(string path)
    {
        return string.IsNullOrWhiteSpace(Endpoint) || string.Equals(Endpoint, path, StringComparison.OrdinalIgnoreCase);
    }

    public static StubScenario Create(string? name, int? delayMs, string? endpoint, int? responseBytes)
    {
        var normalizedName = string.IsNullOrWhiteSpace(name) ? "normal" : name.Trim().ToLowerInvariant();
        if (!SpecialNames.Contains(normalizedName) && !StubScenarioResponder.Responses.ContainsKey(normalizedName))
            throw new ArgumentOutOfRangeException(nameof(name), $"Cenario desconhecido: {normalizedName}.");

        var normalizedEndpoint = string.IsNullOrWhiteSpace(endpoint)
            ? string.Empty
            : "/" + endpoint.Trim().TrimStart('/').ToLowerInvariant();
        var normalizedDelay = Math.Clamp(delayMs ?? (normalizedName == "timeout" ? 15_000 : 750), 0, 60_000);
        var normalizedBytes = Math.Clamp(responseBytes ?? DefaultOversizedResponseBytes, 1_048_577, 64 * 1024 * 1024);
        return new StubScenario(normalizedName, normalizedDelay, normalizedEndpoint, normalizedBytes);
    }
}

internal static class StubScenarioResponder
{
    internal static readonly IReadOnlyDictionary<string, Func<HttpContext, StubScenario, IResult>> Responses =
        new Dictionary<string, Func<HttpContext, StubScenario, IResult>>(StringComparer.Ordinal)
        {
            ["bad-request"] = static (_, _) => Error(StatusCodes.Status400BadRequest, "simulated_bad_request"),
            ["unauthorized"] = static (_, _) => Error(StatusCodes.Status401Unauthorized, "simulated_unauthorized"),
            ["forbidden"] = static (_, _) => Error(StatusCodes.Status403Forbidden, "simulated_forbidden"),
            ["not-found"] = static (_, _) => Error(StatusCodes.Status404NotFound, "simulated_feature_unavailable"),
            ["feature-unavailable"] = static (_, _) => Error(StatusCodes.Status404NotFound, "simulated_feature_unavailable"),
            ["conflict"] = static (_, _) => Error(StatusCodes.Status409Conflict, "simulated_conflict"),
            ["rate-limited"] = static (context, _) => RateLimited(context),
            ["server-error"] = static (_, _) => Error(StatusCodes.Status503ServiceUnavailable, "simulated_service_unavailable"),
            ["validity-error"] = static (_, _) => Results.Json(new { session_is_valid = true, error = "synthetic_failure" }),
            ["array-login"] = static (_, _) => Results.Json(new[] { new { session = "fixture-first" } }),
            ["array-validity"] = static (_, _) => Results.Json(new[] { new { session_is_valid = false } }),
            ["scalar-validity"] = static (_, _) => Results.Json(true),
            ["duplicate-session"] = static (_, _) => Results.Text("{\"session\":\"fixture-first\",\"session\":\"fixture-second\"}", "application/json", Encoding.UTF8),
            ["duplicate-validity"] = static (_, _) => Results.Text("{\"session_is_valid\":false,\"session_is_valid\":true}", "application/json", Encoding.UTF8),
            ["error-envelope"] = static (_, _) => Results.Json(new { error = "synthetic_failure" }),
            ["accepted-pending"] = static (_, _) => Results.StatusCode(StatusCodes.Status202Accepted),
            ["binary-empty-object"] = static (_, _) => Results.Bytes("{}"u8.ToArray(), "application/octet-stream; name=response.json"),
            ["binary-login"] = static (_, _) => Results.Bytes("""{"session":"fixture-first"}"""u8.ToArray(), "application/octet-stream; name=response.json"),
            ["binary-validity"] = static (_, _) => Results.Bytes("""{"session_is_valid":true}"""u8.ToArray(), "application/octet-stream"),
            ["binary-information"] = static (_, _) => Results.Bytes("""{"product_name":"fixture","version":"1"}"""u8.ToArray(), "application/octet-stream"),
            ["duplicate-serial"] = static (_, _) => Results.Text(
                """{"product_name":"fixture","version":"1","serial":"first","serial":"second"}""", "application/json"),
            ["information-error"] = static (_, _) => Results.Json(new { product_name = "fixture", version = "1", error = "synthetic_failure" }),
            ["nested-information"] = static (_, _) => Results.Json(new { product_name = "fixture", version = "1", meta = new { error = "ignored", version = "2" } }),
            ["empty-success"] = static (_, _) => Results.NoContent(),
            ["invalid-json"] = static (_, _) => Results.Text("not-json", "application/json", Encoding.UTF8),
            ["truncated-json"] = static (_, _) => Results.Text("{\"success\":", "application/json", Encoding.UTF8),
            ["unexpected-json"] = static (_, _) => Results.Json(new { success = true, unexpected = new { nested = true, version = 999 } }),
            ["wrong-content-type"] = static (_, _) => Results.Text("{\"success\":true}", "application/octet-stream", Encoding.UTF8),
            ["oversized-response"] = static (_, scenario) => new StubOversizedResult(scenario.ResponseBytes),
            ["network-drop"] = static (_, _) => new StubNetworkDropResult(),
        };

    public static Task<IResult?> TryCreateAsync(HttpContext context, StubRuntimeState runtime, string path) =>
        TryCreateAsync(context, runtime.Scenario, path);

    public static async Task<IResult?> TryCreateAsync(HttpContext context, StubScenario scenario, string path)
    {
        // The session router applies this fault only after the simulated state change.
        if (scenario.Name is "normal" or "session-response-drop" || !scenario.AppliesTo(path))
            return null;

        if (scenario.Name is "slow" or "timeout")
        {
            await Task.Delay(scenario.DelayMs, context.RequestAborted);
            if (scenario.Name == "slow")
                return null;

            return Results.Json(new { error = "simulated_timeout" }, statusCode: StatusCodes.Status504GatewayTimeout);
        }

        if (scenario.Name == "session-expired")
        {
            if (path == "/session_is_valid.fcgi")
                return Results.Json(new { session_is_valid = false });

            if (context.Request.Query.ContainsKey("session"))
                return Error(StatusCodes.Status401Unauthorized, "simulated_session_expired");

            return null;
        }

        return Responses[scenario.Name](context, scenario);
    }

    private static IResult Error(int statusCode, string code) => Results.Json(new { error = code }, statusCode: statusCode);

    private static IResult RateLimited(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "2";
        return Error(StatusCodes.Status429TooManyRequests, "simulated_rate_limit");
    }
}

internal sealed class StubOversizedResult(int responseBytes) : IResult
{
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        httpContext.Response.ContentType = "application/octet-stream";
        httpContext.Response.ContentLength = responseBytes;
        var chunk = new byte[81920];
        Array.Fill(chunk, (byte)'A');

        var remaining = responseBytes;
        while (remaining > 0)
        {
            var length = Math.Min(remaining, chunk.Length);
            await httpContext.Response.Body.WriteAsync(chunk.AsMemory(0, length), httpContext.RequestAborted);
            remaining -= length;
        }
    }
}

internal sealed class StubNetworkDropResult : IResult
{
    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Abort();
        return Task.CompletedTask;
    }
}
