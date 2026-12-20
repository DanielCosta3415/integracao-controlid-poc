using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;

namespace Integracao.ControlID.PoC.E2E;

public sealed partial class CriticalJourneysTests
{
    [Fact(Timeout = 180_000)]
    public async Task Stub_backed_journeys_are_accessible_responsive_and_visually_stable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var environment = await E2EEnvironment.StartAsync(cancellationToken);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true
        });
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = environment.AppUrl.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            Locale = "pt-BR",
            ReducedMotion = ReducedMotion.Reduce
        });
        var page = await context.NewPageAsync();
        var directory = Environment.GetEnvironmentVariable("POC_BROWSER_COVERAGE");
        var snapshots = new List<JsonElement>();
        if (!string.IsNullOrEmpty(directory))
        {
            await page.RouteAsync("**/js/*.js*", async route =>
            {
                var uri = new Uri(route.Request.Url);
                var script = Path.Combine(directory, Path.GetFileName(uri.AbsolutePath));
                if (uri.Authority == environment.AppUrl.Authority && File.Exists(script))
                    await route.FulfillAsync(new() { Path = script, ContentType = "application/javascript" });
                else
                    await route.ContinueAsync();
            });
        }

        async Task CaptureAsync()
        {
            if (!string.IsNullOrEmpty(directory))
                snapshots.Add(JsonSerializer.Deserialize<JsonElement>(
                    await page.EvaluateAsync<string>("() => JSON.stringify(window.__coverage__ || {})")));
        }
        var uploadUrl = new Uri(environment.AppUrl, "/Media/UploadAdVideo").AbsoluteUri;
        var expectedDiagnostics = new HashSet<string>();
        var consoleErrors = new List<string>();
        page.PageError += (_, error) => consoleErrors.Add(error);
        page.Console += (_, message) =>
        {
            if (message.Type != "error")
                return;

            // Chromium reports network errors at URL:line:column. Allow each mock only once.
            if (message.Args.Count == 0 && message.Location.StartsWith(uploadUrl + ":", StringComparison.Ordinal))
            {
                var diagnostic = Regex.Match(message.Text,
                    @"^Failed to load resource: (?:the server responded with a status of (?<key>\d{3})(?: \([^)]*\))?|(?<key>net::ERR_[A-Z_]+))$");
                if (diagnostic.Success && expectedDiagnostics.Remove(diagnostic.Groups["key"].Value))
                    return;
            }
            consoleErrors.Add(message.Text);
        };

        await BootstrapLocalAdministratorAsync(page);
        await ConnectAndAuthenticateStubAsync(page, environment.StubUrl);

        var pages = new[]
        {
            (Path: "/", Name: "home-desktop"),
            (Path: "/OfficialApi", Name: "catalog-desktop"),
            (Path: "/OfficialObjects?endpointId=objects-load&objectName=users&page=1", Name: "objects-desktop"),
            (Path: "/Media", Name: "media-desktop"),
            (Path: "/ProductSpecific", Name: "product-desktop"),
            (Path: "/DocumentedFeatures", Name: "features-desktop"),
            (Path: "/Config/Diagnostics", Name: "diagnostics-desktop"),
            (Path: "/Development/Simulator", Name: "simulator-desktop"),
            (Path: "/Auth/Status", Name: "status-desktop")
        };

        foreach (var target in pages)
        {
            await GoToExpectedPageAsync(page, target.Path);
            await AssertPageQualityAsync(page, target.Path);
            await AssertAccessibilityAsync(page, target.Path);
            await CaptureAsync();
            if (target.Name is "home-desktop" or "objects-desktop" or "media-desktop" or "simulator-desktop")
                await VisualRegression.AssertAsync(page, target.Name, environment.BaselineDirectory, environment.ScreenshotDirectory);
        }

        await page.SetViewportSizeAsync(390, 844);
        foreach (var target in new[] { (Path: "/", Name: "home-mobile"), (Path: "/Media", Name: "media-mobile") })
        {
            await GoToExpectedPageAsync(page, target.Path);
            await AssertPageQualityAsync(page, target.Path);
            await AssertAccessibilityAsync(page, target.Path);
            await CaptureAsync();
            await VisualRegression.AssertAsync(page, target.Name, environment.BaselineDirectory, environment.ScreenshotDirectory);
        }

        await page.Keyboard.PressAsync("Tab");
        var focusedTag = await page.EvaluateAsync<string>("document.activeElement?.tagName || ''");
        Assert.NotEqual("BODY", focusedTag);

        await GoToExpectedPageAsync(page, "/Groups");
        var groups = page.Locator("main .table-responsive > table.table");
        await Assertions.Expect(groups).ToBeVisibleAsync();
        await Assertions.Expect(groups).ToHaveAccessibleNameAsync("Estrutura de agrupamento");
        await Assertions.Expect(groups.Locator("thead th")).ToHaveTextAsync(new[] { "ID", "Nome", "Ações" });
        await CaptureAsync();

        await GoToExpectedPageAsync(page, "/OfficialObjects?objectName=users");
        using var stubClient = new HttpClient { BaseAddress = environment.StubUrl };
        async Task<long> CountModificationsAsync()
        {
            using var status = JsonDocument.Parse(await stubClient.GetStringAsync("/__stub/status", cancellationToken));
            return status.RootElement.GetProperty("requests").TryGetProperty("/modify_objects.fcgi", out var metric)
                ? metric.GetProperty("count").GetInt64() : 0;
        }

        var modifications = await CountModificationsAsync();
        var modifyForm = page.Locator("form[action$='/OfficialObjects/Modify']");
        await modifyForm.Locator("[name='ModifyWhereJson']").FillAsync("{}");
        await modifyForm.Locator("[name='ModifyValuesJson']").FillAsync("""{"name":"fixture"}""");
        await modifyForm.Locator("button[type='submit']").ClickAsync();
        await Assertions.Expect(page.Locator("main .alert-danger")).ToContainTextAsync("Informe um filtro com condições");
        await Assertions.Expect(modifyForm.Locator("[name='ModifyWhereJson']")).ToHaveValueAsync("{}");
        Assert.Equal(modifications, await CountModificationsAsync());
        await GoToExpectedPageAsync(page, "/OfficialObjects?objectName=users");
        var loadForm = page.Locator("form[action$='/OfficialObjects/Load']");
        await loadForm.Locator("textarea[name='LoadWhereJson']").FillAsync("{\"users\":{\"id\":1}}");
        await loadForm.Locator("button[type='submit']").ClickAsync();
        await Assertions.Expect(page.Locator("main pre.app-code-panel").Last).ToContainTextAsync("\"users\"");
        await Assertions.Expect(page.Locator("main .table-responsive > table.table")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("main .table-responsive .table-responsive")).ToHaveCountAsync(0);
        await CaptureAsync();
        await page.SetViewportSizeAsync(1440, 900);
        // A malformed preference must not prevent a new favorite from surviving navigation.
        await page.EvaluateAsync("() => localStorage.setItem('controlid-ui-favorites', '{')");
        await GoToExpectedPageAsync(page, "/");
        await Assertions.Expect(page.Locator("#favoriteModules a")).ToHaveCountAsync(0);
        var search = page.Locator("#moduleSearchInput");
        await search.FillAsync("zzzinexistente");
        await Assertions.Expect(page.Locator("#moduleSearchResults .command-empty")).ToBeVisibleAsync();
        await search.PressAsync("ArrowDown");
        await Assertions.Expect(page.Locator("#moduleSearchResults [role=option]")).ToHaveAttributeAsync("aria-disabled", "true");
        Assert.Null(await search.GetAttributeAsync("aria-activedescendant"));
        await Assertions.Expect(page.Locator("#moduleSearchStatus")).ToHaveTextAsync("Nenhum módulo encontrado para a busca informada.");
        var homeUrl = page.Url;
        await search.PressAsync("Enter");
        await Assertions.Expect(page).ToHaveURLAsync(homeUrl);
        await Assertions.Expect(search).ToBeFocusedAsync();
        await Assertions.Expect(search).ToHaveValueAsync("zzzinexistente");
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-expanded", "true");
        await search.FillAsync("grupos");
        await search.PressAsync("ArrowDown");
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-activedescendant", "moduleSearchOption-0");
        await search.PressAsync("End");
        await search.PressAsync("ArrowUp");
        await search.PressAsync("Home");
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-activedescendant", "moduleSearchOption-0");
        await search.PressAsync("Escape");
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(search).ToBeFocusedAsync();
        await Assertions.Expect(page.Locator("#moduleSearchStatus")).ToHaveTextAsync("Busca fechada.");
        await AssertNavigationAndFavoritesAsync(page, CaptureAsync);
        await CaptureAsync();
        await AssertBatchSelectionAsync(page);
        await CaptureAsync();
        await AssertPendingScenarioAsync(page);
        await CaptureAsync();
        await GoToExpectedPageAsync(page, "/Media/AdMode");
        await Assertions.Expect(page.Locator("#favoriteModules .collection-list__empty")).ToHaveCountAsync(1);
        await AssertClipboardFeedbackAsync(page);
        await AssertVideoFeedbackAsync(page, uploadUrl, expectedDiagnostics);
        await CaptureAsync();
        if (!string.IsNullOrEmpty(directory))
            await File.WriteAllTextAsync(Path.Combine(directory, "razor-snapshots.json"), JsonSerializer.Serialize(snapshots), cancellationToken);
        await AssertLegacyControlsAsync(page, CaptureAsync);
        await CaptureAsync();
        if (!string.IsNullOrEmpty(directory))
            await File.WriteAllTextAsync(Path.Combine(directory, "snapshots.json"), JsonSerializer.Serialize(snapshots), cancellationToken);
        async Task SetScenarioAsync(string name, string endpoint = "/session_is_valid.fcgi")
        {
            using var response = await stubClient.PostAsJsonAsync("/__stub/scenario",
                new { name, endpoint }, cancellationToken);
            response.EnsureSuccessStatusCode();
        }

        await GoToExpectedPageAsync(page, "/Session/Status");
        var probe = page.Locator("#connectionPanel button[formaction$='/Home/TestDeviceConnectivity']");
        var active = page.Locator("#connectionPanelState");
        var original = await active.InnerTextAsync();
        const string information = "/system_information.fcgi";
        try
        {
            await SetScenarioAsync("duplicate-serial", information);
            await probe.PressAsync("Enter");
            await Assertions.Expect(page.Locator("main .alert-warning[role=status]"))
                .ToContainTextAsync("não foi possível identificar o equipamento");
            await Assertions.Expect(active).ToHaveTextAsync(original, new() { UseInnerText = true });
            await AssertAccessibilityAsync(page, "/Session/Status");

            await SetScenarioAsync("nested-information", information);
            await probe.PressAsync("Enter");
            await Assertions.Expect(page.Locator("main .alert-success[role=status]"))
                .ToContainTextAsync("Comunicação OK");
            await Assertions.Expect(active).ToHaveTextAsync(original, new() { UseInnerText = true });
        }
        finally
        {
            await SetScenarioAsync("normal", information);
        }

        var validate = page.GetByRole(AriaRole.Button, new() { Name = "Validar sessão", Exact = true });
        try
        {
            foreach (var scenario in new[] { "validity-error", "array-validity", "scalar-validity" })
            {
                await SetScenarioAsync(scenario);
                await validate.ClickAsync();
                await Assertions.Expect(page.Locator("main .alert-danger[role=status]"))
                    .ToContainTextAsync("Não foi possível confirmar a validade da sessão.");
                await Assertions.Expect(page.Locator("main")).Not.ToContainTextAsync("synthetic_failure");
                await Assertions.Expect(active).ToHaveTextAsync(original, new() { UseInnerText = true });
            }
            await AssertAccessibilityAsync(page, "/Session/Status");
        }
        finally
        {
            await SetScenarioAsync("normal");
        }
        await validate.PressAsync("Enter");
        await Assertions.Expect(page.Locator("main .alert-success[role=status]")).ToContainTextAsync("Sessão válida!");
        await GoToExpectedPageAsync(page, "/OperationModes");
        await SetScenarioAsync("session-expired");
        try
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Validar sessão oficial agora" }).PressAsync("Enter");
            await Assertions.Expect(page.Locator("main .catalog-stat-grid").First).ToContainTextAsync("Inválida");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Refaça o login");
            await AssertPageQualityAsync(page, "/OperationModes/ValidateSession");
            await AssertAccessibilityAsync(page, "/OperationModes/ValidateSession");
        }
        finally
        {
            await SetScenarioAsync("normal");
        }
        await page.GetByRole(AriaRole.Link, new() { Name = "Entrar no equipamento", Exact = true }).PressAsync("Enter");
        await page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/Auth/Login");
        await AuthenticateStubAsync(page);
        await GoToExpectedPageAsync(page, "/Auth/Status");
        var logout = page.GetByRole(AriaRole.Button, new() { Name = "Sair do equipamento", Exact = true });
        await logout.FocusAsync();
        await logout.PressAsync("Enter");
        await Assertions.Expect(page.Locator("main .alert-success[role=status]")).ToContainTextAsync("Resposta de logout aceita.");
        await GoToExpectedPageAsync(page, "/Auth/Status");
        await Assertions.Expect(page.Locator("main .entity-overview")).ToContainTextAsync("Ausente");
        Assert.Empty(consoleErrors);
    }

    private static async Task AssertVideoFeedbackAsync(IPage page, string uploadUrl, HashSet<string> expectedDiagnostics)
    {
        var form = page.Locator("form[data-upload-progress]");
        var input = form.Locator("input[type=file]");
        var submit = form.Locator("button[type=submit]");
        var status = form.Locator("[role=status] [data-upload-status-text]");
        var cancel = form.Locator("[data-upload-cancel]");
        var progress = form.Locator("[role=progressbar]");
        Assert.Equal(uploadUrl, await form.EvaluateAsync<string>("el => el.action"));

        async Task AssertFinishedAsync(string message, bool login = false, bool success = false)
        {
            await Assertions.Expect(status).ToContainTextAsync(message);
            await Assertions.Expect(status).ToBeVisibleAsync();
            await Assertions.Expect(status).ToContainClassAsync(success ? "text-success" : "text-danger");
            await Assertions.Expect(form.Locator("[data-upload-login]")).ToBeVisibleAsync(new() { Visible = login });
            await Assertions.Expect(submit).ToBeEnabledAsync();
            await Assertions.Expect(cancel).ToBeHiddenAsync();
            await Assertions.Expect(progress).ToBeHiddenAsync();
            await Assertions.Expect(progress).ToHaveAttributeAsync("aria-valuenow", "0");
            Assert.Equal(success ? "" : "fixture.mp4", await input.EvaluateAsync<string>("el => el.files[0]?.name ?? ''"));
        }

        await input.SetInputFilesAsync(new FilePayload { Name = "fixture.mp4", MimeType = "video/mp4", Buffer = [1, 2, 3] });
        // Keep a fallback underneath the one-shot routes so a duplicate never reaches the server.
        var unexpectedUploads = 0;
        await page.RouteAsync(uploadUrl, route =>
        {
            unexpectedUploads++;
            return route.AbortAsync();
        });
        await form.EvaluateAsync("""
            form => form.addEventListener("submit", event => event.preventDefault(), { capture: true, once: true })
            """);
        await submit.ClickAsync();
        await Assertions.Expect(progress).ToBeHiddenAsync();
        await Assertions.Expect(cancel).ToBeHiddenAsync();
        await Assertions.Expect(submit).ToBeEnabledAsync();
        Assert.Equal(0, unexpectedUploads);

        await page.EvaluateAsync("""
            () => {
              const send = XMLHttpRequest.prototype.send;
              XMLHttpRequest.prototype.send = function () {
                XMLHttpRequest.prototype.send = send;
                throw new DOMException("Synthetic send failure", "NetworkError");
              };
            }
            """);
        await submit.ClickAsync();
        await AssertFinishedAsync("Não foi possível iniciar o envio.");

        // A fulfilled Playwright route does not reliably emit native upload progress.
        await page.EvaluateAsync("""
            () => {
              const send = XMLHttpRequest.prototype.send;
              XMLHttpRequest.prototype.send = function (body) {
                XMLHttpRequest.prototype.send = send;
                window.pendingVideo = this;
                return send.call(this, body);
              };
            }
            """);
        var pending = new TaskCompletionSource<IRoute>(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.RouteAsync(uploadUrl, route =>
        {
            pending.SetResult(route);
            return Task.CompletedTask;
        }, new() { Times = 1 });
        await submit.ClickAsync();
        var held = await pending.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        try
        {
            Assert.Equal("POST", held.Request.Method);
            await Assertions.Expect(submit).ToHaveAttributeAsync("aria-disabled", "true");
            await Assertions.Expect(progress).ToBeVisibleAsync();
            await Assertions.Expect(progress).ToHaveAccessibleNameAsync("Progresso do envio do vídeo");
            await Assertions.Expect(cancel).ToBeVisibleAsync();
            await form.EvaluateAsync("form => form.requestSubmit()");
            await page.EvaluateAsync("""
                () => pendingVideo.upload.dispatchEvent(new ProgressEvent("progress",
                  { lengthComputable: true, loaded: 1, total: 3 }))
                """);
            await Assertions.Expect(progress).ToHaveAttributeAsync("aria-valuenow", "33");
            await page.EvaluateAsync("""
                () => {
                  pendingVideo.upload.dispatchEvent(new ProgressEvent("progress", { loaded: 2, total: 3 }));
                  pendingVideo.upload.dispatchEvent(new ProgressEvent("progress", { lengthComputable: true, total: 0 }));
                }
                """);
            await Assertions.Expect(progress).ToHaveAttributeAsync("aria-valuenow", "33");
            await page.EvaluateAsync("() => pendingVideo.upload.dispatchEvent(new ProgressEvent('load'))");
            await Assertions.Expect(progress).ToHaveAttributeAsync("aria-valuenow", "100");
            await Assertions.Expect(status).ToContainTextAsync("Aguardando o resultado do processamento");
            await Assertions.Expect(submit).ToHaveAttributeAsync("aria-disabled", "true");
            Assert.Equal(0, unexpectedUploads);
            await cancel.PressAsync("Enter");
            await AssertFinishedAsync("Envio cancelado neste navegador. Confira o estado do equipamento antes de reenviar.");
            await page.EvaluateAsync("""
                () => {
                  pendingVideo.upload.dispatchEvent(new ProgressEvent("progress", { lengthComputable: true, loaded: 1, total: 2 }));
                  pendingVideo.upload.dispatchEvent(new ProgressEvent("load"));
                  pendingVideo.dispatchEvent(new ProgressEvent("load"));
                  pendingVideo.dispatchEvent(new ProgressEvent("error"));
                  delete window.pendingVideo;
                }
                """);
            await AssertFinishedAsync("Envio cancelado neste navegador.");
            await Assertions.Expect(submit).ToBeFocusedAsync();
        }
        finally
        {
            await held.AbortAsync("aborted");
        }

        var leaving = new TaskCompletionSource<IRoute>(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.RouteAsync(uploadUrl, route =>
        {
            leaving.SetResult(route);
            return Task.CompletedTask;
        }, new() { Times = 1 });
        await submit.ClickAsync();
        var leavingRoute = await leaving.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        try
        {
            await Assertions.Expect(submit).ToHaveAttributeAsync("aria-disabled", "true");
            await page.EvaluateAsync("() => window.dispatchEvent(new PageTransitionEvent('pagehide'))");
            await AssertFinishedAsync("Envio cancelado neste navegador.");
        }
        finally
        {
            await leavingRoute.AbortAsync("aborted");
        }

        expectedDiagnostics.Add("net::ERR_CONNECTION_FAILED");
        await page.RouteAsync(uploadUrl, route => route.AbortAsync("connectionfailed"), new() { Times = 1 });
        await submit.ClickAsync();
        await AssertFinishedAsync("Falha de comunicação. Confira o estado do equipamento antes de reenviar.");

        // Only the next synthetic request receives a short browser deadline.
        await page.EvaluateAsync("""
            () => {
              const original = XMLHttpRequest.prototype.send;
              XMLHttpRequest.prototype.send = function (body) {
                XMLHttpRequest.prototype.send = original;
                this.timeout = 750;
                return original.call(this, body);
              };
            }
            """);
        var stalled = new TaskCompletionSource<IRoute>(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.RouteAsync(uploadUrl, route =>
        {
            stalled.SetResult(route);
            return Task.CompletedTask;
        }, new() { Times = 1 });
        await submit.ClickAsync();
        var overdue = await stalled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        try
        {
            await AssertFinishedAsync("O tempo de espera terminou. Confira o estado do equipamento antes de reenviar.");
        }
        finally
        {
            await overdue.AbortAsync("aborted");
        }

        // A success marker is not trustworthy outside an HTML response.
        await page.RouteAsync(uploadUrl, route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/plain",
            Body = "<div id='adModeFeedback' data-upload-response data-outcome='success'><div class='alert'>Recebido</div></div>"
        }), new() { Times = 1 });
        await submit.ClickAsync();
        await AssertFinishedAsync("Resposta inesperada");

        foreach (var (code, body, message) in new[]
        {
            (401, "", "sessão local expirou"),
            (400, "", "envio foi rejeitado"),
            (403, "", "não tem permissão"),
            (413, "", "excede o limite"),
            (429, "", "Limite de solicitações"),
            (503, "", "HTTP 503"),
            (200, "<p>indisponível</p>", "Resposta inesperada"),
            (200, "<div id='adModeFeedback' data-upload-response></div>", "envio não foi confirmado"),
            (200, """
                <div id="adModeFeedback" data-upload-response data-outcome="error"><div class="alert">Rejeitado.</div></div>
                <span data-valmsg-for="VideoFile" class="field-validation-error">Vídeo inválido.</span>
                """, "Rejeitado. Vídeo inválido."),
            (200, """
                <div id="adModeFeedback" data-upload-response data-outcome="success"><div class="alert">Recebido</div></div>
                <div id="adModeHeader"><span class="app-chip app-chip--success">Ativado</span></div>
                <div id="adModeState">Vídeo atualizado</div>
                <div id="adModeTechnical" hidden></div>
                """, "Recebido")
        })
        {
            if (code >= 400)
                expectedDiagnostics.Add(code.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await page.RouteAsync(uploadUrl, route => route.FulfillAsync(new()
            {
                Status = code,
                ContentType = "text/html; charset=utf-8",
                Body = body
            }), new() { Times = 1 });
            await submit.ClickAsync();
            await AssertFinishedAsync(message, login: code == 401, success: message == "Recebido");
        }
        Assert.Equal(0, unexpectedUploads);
        await Assertions.Expect(page.Locator("#adModeHeader .app-chip")).ToHaveTextAsync("Ativado");
        await Assertions.Expect(page.Locator("#adModeState")).ToHaveTextAsync("Vídeo atualizado");
        await Assertions.Expect(page.Locator("#adModeTechnical")).ToBeHiddenAsync();
    }

    private static async Task GoToExpectedPageAsync(IPage page, string path)
    {
        var response = await page.GotoAsync(path, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        Assert.NotNull(response);
        Assert.Equal(200, response.Status);
        Assert.Equal(path.Split('?')[0], new Uri(page.Url).AbsolutePath, ignoreCase: true);
        await Assertions.Expect(page.Locator("main h1").First).ToBeVisibleAsync();
    }

    private static async Task BootstrapLocalAdministratorAsync(IPage page)
    {
        const string testCredential = "E2E-Only-Credential-42!";
        await page.GotoAsync("/Auth/Register", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.Locator("input[name='Name']").FillAsync("Administrador E2E");
        await page.Locator("input[name='Username']").FillAsync("e2e-admin");
        await page.Locator("input[name='Email']").FillAsync("e2e-admin@example.invalid");
        await page.Locator("input[name='Phone']").FillAsync("5511000000000");
        await page.Locator("input[name='Password']").FillAsync(testCredential);
        await page.Locator("input[name='ConfirmPassword']").FillAsync(testCredential);
        await SubmitAsync("/Auth/Register");
        await page.WaitForURLAsync("**/Auth/LocalLogin");

        await page.Locator("input[name='Username']").FillAsync("e2e-admin");
        await page.Locator("input[name='Password']").FillAsync(testCredential);
        await SubmitAsync("/Auth/LocalLogin");
        await page.WaitForURLAsync(url => !new Uri(url).AbsolutePath.Contains("LocalLogin", StringComparison.OrdinalIgnoreCase));

        async Task SubmitAsync(string path)
        {
            var response = await page.RunAndWaitForResponseAsync(
                () => page.Locator($"form[action*='{path}'] button[type='submit']").ClickAsync(),
                r => r.Request.Method == "POST" && new Uri(r.Url).AbsolutePath == path);
            Assert.Equal(302, response.Status);
        }
    }

    private static async Task ConnectAndAuthenticateStubAsync(IPage page, Uri stubUrl)
    {
        await page.GotoAsync("/", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.Locator("select[name='Scheme']").SelectOptionAsync(stubUrl.Scheme);
        await page.Locator("input[name='Host']").FillAsync(stubUrl.Host);
        await page.Locator("input[name='Port']").FillAsync(stubUrl.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await page.Locator("form[action*='ConnectToDevice'] button[type='submit']").First.ClickAsync();
        await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);

        await page.GotoAsync("/Auth/Login", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await AuthenticateStubAsync(page);
    }

    private static async Task AuthenticateStubAsync(IPage page)
    {
        await page.Locator("input[name='Username']").FillAsync("stub-admin");
        await page.Locator("input[name='Password']").FillAsync("stub-password");
        await page.Locator("form[action*='/Auth/Login'] button[type='submit']").ClickAsync();
        await page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/");
        await Assertions.Expect(page.GetByText("Sessão ativa", new PageGetByTextOptions { Exact = true }).First).ToBeVisibleAsync();
    }

    private static async Task AssertPageQualityAsync(IPage page, string path)
    {
        await Assertions.Expect(page.Locator("main#mainContent")).ToBeVisibleAsync();
        var quality = await page.EvaluateAsync<PageQuality>(
            """
            () => ({
              overflow: document.documentElement.scrollWidth > document.documentElement.clientWidth + 1,
              visibleText: (document.body.innerText || '').trim().length,
              mojibake: /Ã[\u0080-\u00BF]|Â[\u0080-\u00BF]|â(?:€|€™|€œ|€)|\uFFFD/.test(document.body.innerText || ''),
              mojibakeSample: ((document.body.innerText || '').match(/.{0,40}(?:Ã[\u0080-\u00BF]|Â[\u0080-\u00BF]|â(?:€|€™|€œ|€)|\uFFFD).{0,40}/) || [''])[0],
              unlabeled: [...document.querySelectorAll('input:not([type=hidden]), select, textarea')]
                .filter(field => !field.labels?.length && !field.getAttribute('aria-label') && !field.getAttribute('aria-labelledby')).length,
              missingAlt: [...document.querySelectorAll('img')].filter(image => !image.hasAttribute('alt')).length
            })
            """);

        Assert.False(quality.Overflow, $"Overflow horizontal em {path}.");
        Assert.True(quality.VisibleText > 20, $"Pagina sem conteudo visivel em {path}.");
        Assert.False(quality.Mojibake, $"Mojibake visivel em {path}: {quality.MojibakeSample}");
        Assert.Equal(0, quality.Unlabeled);
        Assert.Equal(0, quality.MissingAlt);
    }

    private static async Task AssertAccessibilityAsync(IPage page, string path)
    {
        var result = await page.RunAxe();
        var violations = result.Violations
            .Where(static violation => violation.Impact is "critical" or "serious")
            .Select(violation =>
                $"{violation.Id} ({violation.Nodes.Count()} nos): " +
                string.Join(" | ", violation.Nodes.Take(12).Select(node =>
                    $"{node.Target} :: {node.Html}")))
            .ToArray();
        Assert.True(violations.Length == 0, $"Violacoes axe em {path}: {string.Join(", ", violations)}");
    }

    private sealed class PageQuality
    {
        public bool Overflow { get; set; }
        public int VisibleText { get; set; }
        public bool Mojibake { get; set; }
        public string MojibakeSample { get; set; } = string.Empty;
        public int Unlabeled { get; set; }
        public int MissingAlt { get; set; }
    }
}
