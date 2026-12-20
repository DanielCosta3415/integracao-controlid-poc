var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(StubHosting.ResolveUrl(
    Environment.GetEnvironmentVariable("CONTROLID_STUB_URL"), builder.Configuration));
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

var app = builder.Build();
var runtime = new StubRuntimeState(app.Configuration.GetValue<bool>("Stub:StrictContract"),
    app.Configuration.GetValue<int>("Stub:SessionLifetimeSeconds"), app.Services.GetService<TimeProvider>());

StubManagementEndpoints.Map(app, runtime);

app.MapMethods("/{**path}", runtime.StrictContract ? [] : ["GET", "POST"], async (HttpContext context) =>
{
    var request = context.Request;
    var path = StubHosting.NormalizePath(request.Path);
    var arrival = runtime.BeginRequest(path, request.Query);
    var startedAt = TimeProvider.System.GetTimestamp();

    try
    {
        if (runtime.StrictContract && StubContract.CheckRoute(request, path) is { } routeError)
            return routeError;

        System.Text.Json.Nodes.JsonNode? bodyJson = null;
        if (runtime.StrictContract)
        {
            bodyJson = await StubRequestBodyReader.ReadJsonAsync(request, context.RequestAborted, strict: true);
            if (StubContract.CheckBody(request, path, bodyJson) is { } bodyError)
                return bodyError;
        }

        var scenarioResult = await StubScenarioResponder.TryCreateAsync(context, arrival.Scenario, path);
        if (scenarioResult != null)
            return scenarioResult;

        if (!runtime.StrictContract)
            bodyJson = await StubRequestBodyReader.ReadJsonAsync(request, context.RequestAborted);
        lock (arrival.Device)
            return StubEndpointRouter.Route(request, path, bodyJson, arrival);
    }
    catch (BadHttpRequestException ex)
    {
        return StubContract.Error(ex.StatusCode, "invalid_body", ex.Message);
    }
    finally
    {
        arrival.Statistics.Record(TimeProvider.System.GetElapsedTime(startedAt));
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] scenario={arrival.Scenario.Name}");
    }
});

app.Run();

internal static class StubHosting
{
    internal static string ResolveUrl(string? environmentUrl, IConfiguration configuration) =>
        environmentUrl ?? configuration["Stub:Url"] ?? "http://127.0.0.1:6600";

    internal static string NormalizePath(PathString path) => path.Value?.ToLowerInvariant() ?? "/";
}
