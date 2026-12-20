using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Integracao.ControlID.PoC.E2E;

internal sealed class E2EEnvironment : IAsyncDisposable
{
    private readonly List<Process> _processes = [];
    private readonly List<Task> _logDrains = [];
    private readonly string _runtimeDirectory;
    private bool PushFixture { get; init; }
    private Process? _primary;

    private E2EEnvironment(string root, string runtimeDirectory, Uri appUrl, Uri stubUrl)
    {
        Root = root;
        _runtimeDirectory = runtimeDirectory;
        AppUrl = appUrl;
        StubUrl = stubUrl;
    }

    public string Root { get; }
    public Uri AppUrl { get; }
    public Uri StubUrl { get; }
    public string ScreenshotDirectory => Path.Combine(Root, "artifacts", "e2e", "screenshots");
    public string BaselineDirectory => Path.Combine(Root, "tests", "Integracao.ControlID.PoC.E2E", "Snapshots");

    public static async Task<E2EEnvironment> StartAsync(CancellationToken cancellationToken, bool pushFixture = false)
    {
        var root = FindRepositoryRoot();
        var runtimeDirectory = Path.Combine(root, "artifacts", "e2e", "runtime", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runtimeDirectory);

        var appUrl = new Uri($"http://127.0.0.1:{GetAvailablePort()}");
        var stubUrl = new Uri($"http://127.0.0.1:{GetAvailablePort()}");
        var environment = new E2EEnvironment(root, runtimeDirectory, appUrl, stubUrl) { PushFixture = pushFixture };

        try
        {
            environment._processes.Add(environment.StartDotnetProcess(
                Path.Combine(root, "tools", "ControlIdDeviceStub", "bin", "Debug", "net10.0", "ControlIdDeviceStub.dll"),
                "stub",
                new Dictionary<string, string?> { ["CONTROLID_STUB_URL"] = stubUrl.ToString().TrimEnd('/') }));
            await WaitUntilReadyAsync(new Uri(stubUrl, "/__stub/status"), cancellationToken);

            environment._primary = await environment.StartAppAsync(appUrl, cancellationToken);
            return environment;
        }
        catch
        {
            await environment.DisposeAsync();
            throw;
        }
    }

    public async Task RestartAppAsync(CancellationToken cancellationToken)
    {
        var app = _primary ?? throw new InvalidOperationException("Servidor principal indisponível.");
        app.Kill();
        await app.WaitForExitAsync(cancellationToken);
        _primary = await StartAppAsync(AppUrl, cancellationToken);
    }

    public async Task<Uri> StartPeerAsync(CancellationToken cancellationToken)
    {
        var peer = new Uri($"http://127.0.0.1:{GetAvailablePort()}");
        await StartAppAsync(peer, cancellationToken);
        return peer;
    }

    private async Task<Process> StartAppAsync(Uri url, CancellationToken cancellationToken)
    {
        var app = StartDotnetProcess(
            Path.Combine(Root, "bin", "Debug", "net10.0", "Integracao.ControlID.PoC.dll"),
            $"app-{_processes.Count}",
            new Dictionary<string, string?>
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Development",
                ["ASPNETCORE_URLS"] = url.ToString().TrimEnd('/'),
                ["ConnectionStrings__DefaultConnection"] = $"Data Source={Path.Combine(_runtimeDirectory, "e2e.db")}",
                ["DataProtection__KeyPath"] = Path.Combine(_runtimeDirectory, "data-protection-keys"),
                ["Push__Origins__0__RemoteIp"] = PushFixture ? "127.0.0.1" : null,
                ["Push__Origins__0__DeviceId"] = PushFixture ? "restart-fixture" : null,
                ["Database__ApplyMigrationsOnStartup"] = url == AppUrl ? "true" : "false",
                ["Session__CookieSecure"] = "SameAsRequest",
                ["CallbackSecurity__RequireSharedKey"] = "false",
                ["CallbackSecurity__RequireSignedRequests"] = "false",
                ["ControlIDApi__RequireAllowedDeviceHosts"] = "false",
                ["Demo__StubUrl"] = StubUrl.ToString().TrimEnd('/'),
                ["OpenApi__Enabled"] = "true"
            });
        _processes.Add(app);
        await WaitUntilReadyAsync(new Uri(url, "/health/ready"), cancellationToken);
        return app;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var process in _processes.AsEnumerable().Reverse())
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                continue;
            }
        }

        try
        {
            await Task.WhenAll(_logDrains).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            foreach (var process in _processes)
                process.Dispose();
            if (Directory.Exists(_runtimeDirectory))
                Directory.Delete(_runtimeDirectory, recursive: true);
        }
    }

    private Process StartDotnetProcess(string assemblyPath, string name, IReadOnlyDictionary<string, string?> environment)
    {
        if (!File.Exists(assemblyPath))
            throw new FileNotFoundException($"Compile a solucao e o simulador antes do E2E: {assemblyPath}", assemblyPath);

        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(assemblyPath);
        foreach (var item in environment)
            startInfo.Environment[item.Key] = item.Value;

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Nao foi possivel iniciar {name}.");
        _logDrains.Add(DrainOutputAsync(process.StandardOutput, Path.Combine(_runtimeDirectory, $"{name}.stdout.log")));
        _logDrains.Add(DrainOutputAsync(process.StandardError, Path.Combine(_runtimeDirectory, $"{name}.stderr.log")));
        return process;
    }

    private static async Task DrainOutputAsync(StreamReader reader, string outputPath)
    {
        await using var writer = new StreamWriter(outputPath, append: true);
        while (await reader.ReadLineAsync() is { } line)
            await writer.WriteLineAsync(line);
    }

    private static async Task WaitUntilReadyAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        Exception? lastError = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                using var response = await client.GetAsync(uri, cancellationToken);
                if (response.IsSuccessStatusCode)
                    return;
            }
            catch (HttpRequestException ex)
            {
                lastError = ex;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
            }

            await Task.Delay(250, cancellationToken);
        }

        throw new TimeoutException($"O endpoint {uri} nao ficou pronto.", lastError);
    }

    private static int GetAvailablePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Integracao.ControlID.PoC.sln")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Raiz do repositorio nao encontrada.");
    }
}
