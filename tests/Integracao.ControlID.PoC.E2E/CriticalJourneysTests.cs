using System.Text.Json;
using System.Text.RegularExpressions;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;

namespace Integracao.ControlID.PoC.E2E;

public sealed class CriticalJourneysTests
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
            await File.WriteAllTextAsync(Path.Combine(directory, "snapshots.json"), JsonSerializer.Serialize(snapshots), cancellationToken);
        Assert.Empty(consoleErrors);
    }

    private static async Task AssertNavigationAndFavoritesAsync(IPage page, Func<Task> captureAsync)
    {
        var summary = page.Locator("#domain-summary-api");
        var panel = page.Locator("#domain-panel-api");
        var favorite = panel.Locator("[data-favorite-toggle][data-module-key='OfficialApi:Index']");
        await summary.PressAsync("Enter");
        await Assertions.Expect(summary).ToHaveAttributeAsync("aria-expanded", "true");
        await Assertions.Expect(panel).ToHaveAttributeAsync("aria-hidden", "false");
        await Assertions.Expect(favorite).ToHaveAccessibleNameAsync("Favorito: Catálogo oficial");
        await Assertions.Expect(favorite).ToHaveAttributeAsync("aria-pressed", "false");
        await favorite.PressAsync("Space");
        await Assertions.Expect(favorite).ToHaveAttributeAsync("aria-pressed", "true");
        await favorite.PressAsync("Escape");
        await Assertions.Expect(panel).ToBeHiddenAsync();
        await Assertions.Expect(summary).ToBeFocusedAsync();

        var search = page.Locator("#moduleSearchInput");
        await search.FillAsync("mapa funcional");
        await search.PressAsync("ArrowDown");
        await Assertions.Expect(page.Locator("#moduleSearchResults [aria-selected=true]")).ToHaveAttributeAsync("href", "/Workspace");
        await captureAsync();
        await search.PressAsync("Enter");
        await page.WaitForURLAsync("**/Workspace");
        await Assertions.Expect(page.Locator("main h1").First).ToHaveTextAsync("Mapa funcional da PoC");

        var collections = page.Locator("#moduleCollections > summary");
        var pinned = page.Locator("#favoriteModules a");
        await collections.PressAsync("Enter");
        await Assertions.Expect(pinned).ToBeVisibleAsync();
        await Assertions.Expect(pinned).ToHaveAttributeAsync("href", "/OfficialApi");
        await Assertions.Expect(page.Locator("#recentModules a").First).ToHaveAttributeAsync("href", "/Workspace");
        await pinned.PressAsync("Escape");
        await Assertions.Expect(pinned).ToBeHiddenAsync();
        await Assertions.Expect(collections).ToBeFocusedAsync();
        await collections.PressAsync("Enter");
        await captureAsync();
        await pinned.ClickAsync();
        await page.WaitForURLAsync("**/OfficialApi");
        await Assertions.Expect(page.Locator("main h1").First).ToHaveTextAsync("Catálogo oficial da API Control iD");
        await Assertions.Expect(page.Locator("#recentModules a").First).ToHaveAttributeAsync("href", "/OfficialApi");

        // The pinned module is also the most recent visit. It must appear only once.
        await page.Mouse.MoveAsync(0, 0);
        await search.FocusAsync();
        var options = page.Locator("#moduleSearchResults [role=option]");
        await Assertions.Expect(options).ToHaveCountAsync(2);
        await Assertions.Expect(options.First).ToHaveAttributeAsync("href", "/OfficialApi");
        await Assertions.Expect(options.Last).ToHaveAttributeAsync("href", "/Workspace");
        var selected = page.Locator("#moduleSearchResults [aria-selected=true]");
        await search.PressAsync("Home");
        await Assertions.Expect(selected).ToHaveAttributeAsync("href", "/OfficialApi");
        await search.PressAsync("ArrowUp");
        await Assertions.Expect(selected).ToHaveAttributeAsync("href", "/Workspace");
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-activedescendant", "moduleSearchOption-1");
        await search.PressAsync("ArrowDown");
        await Assertions.Expect(selected).ToHaveAttributeAsync("href", "/OfficialApi");
        await options.Last.HoverAsync();
        await Assertions.Expect(selected).ToHaveAttributeAsync("href", "/Workspace");
        await Assertions.Expect(options.First).ToHaveAttributeAsync("aria-selected", "false");
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-activedescendant", "moduleSearchOption-1");
        await Assertions.Expect(search).ToBeFocusedAsync();
        await search.PressAsync("Escape");
        await Assertions.Expect(page.Locator("#moduleSearchResults")).ToBeHiddenAsync();
        Assert.Null(await search.GetAttributeAsync("aria-activedescendant"));
        await Assertions.Expect(search).ToBeFocusedAsync();

        await summary.PressAsync("Enter");
        await Assertions.Expect(favorite).ToHaveAttributeAsync("aria-pressed", "true");
        await favorite.PressAsync("Space");
        await Assertions.Expect(favorite).ToHaveAttributeAsync("aria-pressed", "false");
        await Assertions.Expect(pinned).ToHaveCountAsync(0);
    }

    private static async Task AssertBatchSelectionAsync(IPage page)
    {
        await GoToExpectedPageAsync(page, "/AdvancedOfficial/FacialEnroll");
        var files = page.Locator("input[name='BatchFiles']");
        var batch = Enumerable.Range(1, 21).Select(index => new FilePayload
        {
            Name = $"fixture-{index}.png",
            MimeType = "image/png",
            Buffer = [0]
        }).ToArray();

        await files.SetInputFilesAsync(batch);
        await Assertions.Expect(files).ToHaveJSPropertyAsync("validationMessage", "Selecione no máximo 20 arquivos.");
        Assert.False(await files.EvaluateAsync<bool>("el => el.checkValidity()"));

        // Generate 20 MiB + 1 byte in Chromium, keeping each file within its individual limit.
        var oversizedBatchIsValid = await files.EvaluateAsync<bool>("""
            input => {
              const selection = new DataTransfer();
              const chunk = new Blob([new Uint8Array(5 * 1024 * 1024)], { type: "image/png" });
              for (let i = 0; i < 4; i++) {
                selection.items.add(new File([chunk], `part-${i}.png`, { type: chunk.type }));
              }
              selection.items.add(new File(["x"], "extra.png", { type: chunk.type }));
              input.files = selection.files;
              input.dispatchEvent(new Event("change", { bubbles: true }));
              return input.checkValidity();
            }
            """);
        Assert.False(oversizedBatchIsValid);
        await Assertions.Expect(files).ToHaveJSPropertyAsync("validationMessage", "O conjunto selecionado excede 20 MB.");

        await files.SetInputFilesAsync(batch[..20]);
        await Assertions.Expect(files).ToHaveJSPropertyAsync("validationMessage", "");
        Assert.True(await files.EvaluateAsync<bool>("el => el.files.length === 20 && el.checkValidity()"));
    }

    private static async Task AssertPendingScenarioAsync(IPage page)
    {
        await GoToExpectedPageAsync(page, "/Development/Simulator");
        var form = page.Locator("form[action$='/Development/ApplyScenario']");
        var submit = form.Locator("button[type=submit]");
        var reset = page.Locator("form[action$='/Development/ResetSimulator'] button[type=submit]");
        await Assertions.Expect(submit).ToBeEnabledAsync();
        // Keep the submitting document in place without changing the stub's scenario.
        await form.Locator("[name=Endpoint]").FillAsync("/system_information.fcgi");
        Assert.True(await form.EvaluateAsync<bool>("form => form.checkValidity()"));
        var action = await form.EvaluateAsync<string>("form => form.action");
        Assert.Equal("/Development/ApplyScenario", new Uri(action).AbsolutePath);
        await page.RouteAsync(action, route => route.FulfillAsync(new() { Status = 204 }), new() { Times = 1 });
        var request = await page.RunAndWaitForRequestAsync(() => submit.ClickAsync(), action);
        Assert.Equal("POST", request.Method);
        await Assertions.Expect(form).ToHaveAttributeAsync("aria-busy", "true");
        await Assertions.Expect(submit).ToBeDisabledAsync();
        await Assertions.Expect(submit).ToHaveAccessibleNameAsync("Aplicando cenário...");
        await Assertions.Expect(reset).ToBeEnabledAsync();
    }

    private static async Task AssertClipboardFeedbackAsync(IPage page)
    {
        var panel = page.Locator("details.raw-panel").First;
        if (await panel.GetAttributeAsync("open") == null)
            await panel.Locator("summary").ClickAsync();
        var copy = panel.Locator("[data-copy-target]");
        await page.EvaluateAsync("""
            () => Object.defineProperty(navigator, 'clipboard', {
              configurable: true,
              value: { writeText: async text => { window.copiedPanel = text; } }
            }) && true
            """);
        await copy.ClickAsync();
        await Assertions.Expect(copy).ToHaveTextAsync("Copiado");
        Assert.True(await panel.EvaluateAsync<bool>("el => !!window.copiedPanel && window.copiedPanel === el.querySelector('pre').textContent"));
        // Retry while the success label is still visible; never keep it as the default.
        await page.EvaluateAsync("() => { navigator.clipboard.writeText = async () => { throw new Error('Denied'); }; }");
        await copy.ClickAsync();
        await Assertions.Expect(copy).ToHaveTextAsync("Falhou");
        await Assertions.Expect(copy).ToHaveTextAsync("Copiar");

        // Simulate an insecure context without touching the system clipboard.
        await page.EvaluateAsync("""
            () => {
              Object.defineProperty(navigator, 'clipboard', { configurable: true, value: undefined });
              window.copyAttempts = [];
              document.execCommand = command => {
                const field = document.activeElement;
                window.copyAttempts.push({
                  command, field, text: field.value.slice(field.selectionStart, field.selectionEnd)
                });
                return true;
              };
            }
            """);
        var source = panel.Locator("pre");
        var sourceId = await source.GetAttributeAsync("id");
        try
        {
            // A stale toolbar must not copy another panel or report success.
            await source.EvaluateAsync("el => el.removeAttribute('id')");
            await copy.ClickAsync();
            await Assertions.Expect(copy).ToHaveTextAsync("Copiar");
            Assert.Equal(0, await page.EvaluateAsync<int>("window.copyAttempts.length"));

            await source.EvaluateAsync("(el, id) => el.id = id", sourceId);
            await copy.ClickAsync();
            await Assertions.Expect(copy).ToHaveTextAsync("Copiado");
            Assert.Equal(1, await page.EvaluateAsync<int>("window.copyAttempts.length"));
            Assert.Equal("copy", await page.EvaluateAsync<string>("window.copyAttempts[0].command"));
            // A textarea normalizes CRLF and CR to LF, without trimming other whitespace.
            Assert.True(await source.EvaluateAsync<bool>("""el => window.copyAttempts[0].text === el.textContent.replace(/\r\n?/g, '\n')"""));
            Assert.False(await page.EvaluateAsync<bool>("window.copyAttempts[0].field.isConnected"));
            await Assertions.Expect(copy).ToBeFocusedAsync();
            await Assertions.Expect(copy).ToHaveTextAsync("Copiar");

            foreach (var throws in new[] { false, true })
            {
                await page.EvaluateAsync("""
                    throws => {
                      document.execCommand = () => {
                        window.copyAttempts.push({field: document.activeElement});
                        if (throws) throw new Error("Denied");
                        return false;
                      };
                    }
                    """, throws);
                await copy.ClickAsync();
                await Assertions.Expect(copy).ToHaveTextAsync("Falhou");
                Assert.False(await page.EvaluateAsync<bool>("window.copyAttempts.at(-1).field.isConnected"));
                await Assertions.Expect(copy).ToBeFocusedAsync();
                await Assertions.Expect(copy).ToHaveTextAsync("Copiar");
            }
        }
        finally
        {
            await source.EvaluateAsync("(el, id) => el.id = id", sourceId);
            await page.EvaluateAsync("""
                () => {
                  delete document.execCommand;
                  delete navigator.clipboard;
                  delete window.copyAttempts;
                  delete window.copiedPanel;
                }
                """);
        }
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
            await Assertions.Expect(cancel).ToBeVisibleAsync();
            await cancel.PressAsync("Enter");
            await AssertFinishedAsync("Envio cancelado neste navegador. Confira o estado do equipamento antes de reenviar.");
            await Assertions.Expect(submit).ToBeFocusedAsync();
        }
        finally
        {
            await held.AbortAsync("aborted");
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
        await page.Locator("form[action*='/Auth/Register'] button[type='submit']").ClickAsync();
        await page.WaitForURLAsync("**/Auth/LocalLogin");

        await page.Locator("input[name='Username']").FillAsync("e2e-admin");
        await page.Locator("input[name='Password']").FillAsync(testCredential);
        await page.Locator("form[action*='/Auth/LocalLogin'] button[type='submit']").ClickAsync();
        await page.WaitForURLAsync(url => !new Uri(url).AbsolutePath.Contains("LocalLogin", StringComparison.OrdinalIgnoreCase));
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
