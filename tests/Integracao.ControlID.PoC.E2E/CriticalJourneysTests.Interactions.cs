using Microsoft.Playwright;

namespace Integracao.ControlID.PoC.E2E;

public sealed partial class CriticalJourneysTests
{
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
        await search.FocusAsync();
        // Exceed the 40-term cache and revisit the original term without relying on debounce timing.
        var revisited = await search.EvaluateAsync<string[]>("""
            input => {
              const lookup = value => {
                input.value = value;
                input.dispatchEvent(new Event("input", { bubbles: true }));
                input.dispatchEvent(new KeyboardEvent("keydown", { key: "Home", bubbles: true, cancelable: true }));
                return document.querySelector("#moduleSearchResults [aria-selected=true]")?.getAttribute("href") ?? "";
              };
              const first = lookup("mapa funcional");
              for (let i = 0; i < 42; i++) {
                if (lookup("zzzinexistente-" + i)) throw new Error("Stale module after search");
              }
              return [first, lookup("MAPA FUNCIONAL")];
            }
            """);
        Assert.Equal(new[] { "/Workspace", "/Workspace" }, revisited);
        // Enter commits IME text; it must not activate a module during composition.
        await search.EvaluateAsync("""
            input => {
              input.dispatchEvent(new CompositionEvent("compositionstart", { bubbles: true }));
              input.value = "mapa funcional";
              input.dispatchEvent(new InputEvent("input", { bubbles: true, isComposing: true }));
              input.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", isComposing: true, bubbles: true, cancelable: true }));
            }
            """);
        await Assertions.Expect(search).ToBeFocusedAsync();
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(page.Locator("#moduleSearchResults")).ToBeHiddenAsync();
        await search.EvaluateAsync("input => input.dispatchEvent(new CompositionEvent('compositionend', { bubbles: true }))");
        await Assertions.Expect(page.Locator("#moduleSearchResults a").First).ToBeVisibleAsync();
        await search.PressAsync("ArrowDown");
        await Assertions.Expect(page.Locator("#moduleSearchResults [aria-selected=true]")).ToHaveAttributeAsync("href", "/Workspace");
        // Keep one activation in this document to check history before following the real link.
        await page.Locator("#moduleSearchResults [aria-selected=true]").EvaluateAsync(
            "link => link.addEventListener('click', event => event.preventDefault(), {once:true})");
        await search.PressAsync("Enter");
        await Assertions.Expect(page.Locator("#recentModules a[href='/Workspace']")).ToHaveCountAsync(1);
        await captureAsync();
        await search.FillAsync("mapa funcional");
        await search.PressAsync("Home");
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
        var endpoint = form.Locator("[name=Endpoint]");
        const string target = "/system_information.fcgi";
        await endpoint.FillAsync(target);
        Assert.True(await form.EvaluateAsync<bool>("form => form.checkValidity()"));
        var action = await form.EvaluateAsync<string>("form => form.action");
        Assert.Equal("/Development/ApplyScenario", new Uri(action).AbsolutePath);
        var requests = 0;
        await page.RouteAsync(action, route =>
        {
            Interlocked.Increment(ref requests);
            return route.FulfillAsync(new() { Status = 204 });
        });
        // Count submit events too: Chromium can coalesce successive form navigations.
        await form.EvaluateAsync("""
            form => {
              window.scenarioSubmits = 0;
              form.addEventListener("submit", () => window.scenarioSubmits++);
            }
            """);
        var response = await page.RunAndWaitForResponseAsync(() => submit.ClickAsync(), action);
        Assert.Equal(204, response.Status);
        Assert.Equal("POST", response.Request.Method);
        Assert.True(response.Request.PostData?.Split('&').Any(field =>
            System.Net.WebUtility.UrlDecode(field) == $"Endpoint={target}") == true);
        await Assertions.Expect(form).ToHaveAttributeAsync("aria-busy", "true");
        await Assertions.Expect(submit).ToBeDisabledAsync();
        await Assertions.Expect(submit).ToHaveAccessibleNameAsync("Aplicando cenário...");
        await endpoint.PressAsync("Enter");
        await Assertions.Expect(endpoint).ToHaveValueAsync(target);
        await Assertions.Expect(submit).ToBeDisabledAsync();
        await Assertions.Expect(reset).ToBeEnabledAsync();
        await AssertAccessibilityAsync(page, "/Development/Simulator (pendente)");
        Assert.Equal(1, await page.EvaluateAsync<int>("window.scenarioSubmits"));
        Assert.Equal(1, Volatile.Read(ref requests));
    }

    private static async Task AssertLegacyControlsAsync(IPage page, Func<Task> captureAsync)
    {
        // Exercise the legacy markup contracts with the same scripts as the Razor page.
        const string path = "/e2e/legacy";
        var action = new Uri(new Uri(page.Url), "/e2e/confirm").AbsoluteUri;
        var requests = 0;
        await page.RouteAsync(action, route =>
        {
            Interlocked.Increment(ref requests);
            return route.FulfillAsync(new() { Status = 204 });
        });
        await page.RouteAsync(new Uri(new Uri(page.Url), path).AbsoluteUri, route => route.FulfillAsync(new()
        {
            ContentType = "text/html; charset=utf-8",
            Body = """
                <!doctype html><html lang="pt-BR"><title>Controles E2E</title>
                <main><h1>Controles E2E</h1>
                  <section data-nav-group="e2e">
                    <button data-group-toggle="e2e">Módulos</button>
                  </section>
                  <div class="alert alert-warning show">Aviso E2E
                    <button data-bs-dismiss="alert" title="Fechar alerta"></button>
                  </div>
                  <div class="alert alert-info">Informação E2E</div>
                  <button data-group-toggle="missing">Grupo sem painel</button>
                  <button data-favorite-toggle data-module-key="removed">Favorito antigo</button>
                  <button data-bs-dismiss="alert">Fechar aviso anterior</button>
                  <form method="post" action="/e2e/upload" data-upload-progress>
                    <button type="submit">Enviar arquivo</button>
                  </form>
                  <form method="post" action="/e2e/confirm" data-confirm="Confirmar teste?" data-pending-label="">
                    <h2>Perfil</h2>
                    <select><option>Teste</option></select>
                    <label for="notes">Notas</label><textarea id="notes">Observação</textarea>
                    <input type="submit" value="Confirmar">
                  </form>
                </main>
                <script src="/js/site-forms.js"></script><script src="/js/site.js"></script>
                <script src="/js/site-content.js"></script>
                <script src="/js/site.js"></script><script src="/js/site-content.js"></script>
                </html>
                """
        }));
        await GoToExpectedPageAsync(page, path);
        var group = page.GetByRole(AriaRole.Button, new() { Name = "Módulos" });
        Assert.Null(await group.GetAttributeAsync("aria-label"));
        await Assertions.Expect(group).ToHaveAttributeAsync("aria-expanded", "true");
        await group.PressAsync("Space");
        await Assertions.Expect(group).ToHaveAttributeAsync("aria-expanded", "false");
        await captureAsync();
        await GoToExpectedPageAsync(page, path);
        await Assertions.Expect(group).ToHaveAttributeAsync("aria-expanded", "false");
        await group.PressAsync("Enter");
        await Assertions.Expect(group).ToHaveAttributeAsync("aria-expanded", "true");

        var warning = page.GetByRole(AriaRole.Alert);
        var info = page.GetByRole(AriaRole.Status);
        await Assertions.Expect(warning).ToHaveAttributeAsync("aria-live", "assertive");
        await Assertions.Expect(warning).ToHaveAttributeAsync("aria-atomic", "true");
        await Assertions.Expect(info).ToHaveAttributeAsync("aria-live", "polite");
        await Assertions.Expect(page.Locator("select")).ToHaveAccessibleNameAsync("Perfil");
        await Assertions.Expect(page.Locator("#notes")).ToHaveAccessibleNameAsync("Notas");
        Assert.Null(await page.Locator("#notes").GetAttributeAsync("aria-label"));
        await AssertAccessibilityAsync(page, path);
        await warning.GetByRole(AriaRole.Button, new() { Name = "Fechar alerta" }).PressAsync("Enter");
        await Assertions.Expect(page.Locator(".alert-warning")).ToHaveCountAsync(0);
        await Assertions.Expect(info).ToHaveTextAsync("Informação E2E");

        var orphan = page.Locator("[data-group-toggle=missing]");
        await orphan.ClickAsync();
        Assert.Null(await orphan.GetAttributeAsync("aria-expanded"));
        await Assertions.Expect(group).ToHaveAttributeAsync("aria-expanded", "true");
        var favorite = page.Locator("[data-favorite-toggle]");
        await favorite.ClickAsync();
        Assert.Null(await favorite.GetAttributeAsync("aria-pressed"));
        await Assertions.Expect(favorite).ToHaveTextAsync("Favorito antigo");
        await page.GetByText("Fechar aviso anterior").ClickAsync();
        await Assertions.Expect(info).ToBeVisibleAsync();

        // Older forms can lack a status region. A completed request must still release the submitter.
        var uploadUrl = new Uri(new Uri(page.Url), "/e2e/upload").AbsoluteUri;
        await page.RouteAsync(uploadUrl, route => route.FulfillAsync(new() { Status = 204 }));
        var upload = page.Locator("[data-upload-progress] button");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var completed = await page.RunAndWaitForResponseAsync(() => upload.ClickAsync(), uploadUrl);
            Assert.Equal("POST", completed.Request.Method);
            Assert.Equal("XMLHttpRequest", await completed.Request.HeaderValueAsync("X-Requested-With"));
            await Assertions.Expect(upload).Not.ToHaveAttributeAsync("aria-disabled", "true");
        }

        var submit = page.Locator("input[type=submit]");
        var dialogs = new List<string>();
        Task decision = Task.CompletedTask;
        void OnDialog(object? sender, IDialog dialog)
        {
            dialogs.Add($"{dialog.Type}: {dialog.Message}");
            decision = dialogs.Count == 2 ? dialog.AcceptAsync() : dialog.DismissAsync();
        }

        page.Dialog += OnDialog;
        try
        {
            await submit.PressAsync("Enter");
            await decision;
            Assert.Equal("confirm: Confirmar teste?", Assert.Single(dialogs));
            await Assertions.Expect(submit).ToBeFocusedAsync();
            await Assertions.Expect(submit).ToBeEnabledAsync();
            await Assertions.Expect(submit).ToHaveValueAsync("Confirmar");
            Assert.Null(await page.Locator("form[data-confirm]").GetAttributeAsync("aria-busy"));
            Assert.Equal(0, Volatile.Read(ref requests));

            var response = await page.RunAndWaitForResponseAsync(() => submit.PressAsync("Enter"), action);
            await decision;
            Assert.Equal(new[] { "confirm: Confirmar teste?", "confirm: Confirmar teste?" }, dialogs);
            Assert.Equal("POST", response.Request.Method);
            Assert.Equal(1, Volatile.Read(ref requests));
            await Assertions.Expect(submit).ToBeDisabledAsync();
            await Assertions.Expect(submit).ToHaveValueAsync("Processando...");
            await Assertions.Expect(page.Locator("form[data-confirm]")).ToHaveAttributeAsync("aria-busy", "true");
        }
        finally
        {
            page.Dialog -= OnDialog;
        }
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
}
