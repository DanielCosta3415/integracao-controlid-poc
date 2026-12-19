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
        await search.PressAsync("ArrowUp");
        await Assertions.Expect(selected).ToHaveAttributeAsync("href", "/Workspace");
        await search.PressAsync("ArrowLeft");
        await Assertions.Expect(search).ToBeFocusedAsync();
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-activedescendant", "moduleSearchOption-1");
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
        await search.PressAsync("Escape");
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-expanded", "false");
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

    private static async Task AssertClipboardFeedbackAsync(IPage page)
    {
        var panel = page.Locator("details.raw-panel").First;
        if (await panel.GetAttributeAsync("open") == null)
            await panel.Locator("summary").ClickAsync();
        var copy = panel.Locator("[data-copy-target]");
        // Capture short-lived labels even when the CI runner pauses after a click.
        async Task ClickAndCheckFeedbackAsync(string expected, bool retryOnSuccess = false)
        {
            await copy.EvaluateAsync("""
                (button, retryOnSuccess) => {
                  window.copyLabels = [];
                  window.copyObserver = new MutationObserver(() => {
                    const label = button.textContent.trim();
                    window.copyLabels.push(label);
                    // Retry before the reset timer can run, without a round trip to the test runner.
                    if (retryOnSuccess && window.copyLabels.length === 1 && label === "Copiado") {
                      navigator.clipboard.writeText = async () => { throw new Error("Denied"); };
                      button.click();
                    }
                  });
                  window.copyObserver.observe(button, { childList: true, subtree: true, characterData: true });
                }
                """, retryOnSuccess);
            try
            {
                await copy.ClickAsync();
                var sequence = retryOnSuccess ? new[] { expected, "Falhou", "Copiar" } : new[] { expected, "Copiar" };
                await page.WaitForFunctionAsync("count => window.copyLabels.length >= count", sequence.Length, new() { Timeout = 5000 });
                Assert.Equal(sequence, await page.EvaluateAsync<string[]>("window.copyLabels"));
            }
            finally
            {
                await page.EvaluateAsync("() => { window.copyObserver.disconnect(); delete window.copyObserver; delete window.copyLabels; }");
            }
        }

        await page.EvaluateAsync("""
            () => Object.defineProperty(navigator, 'clipboard', {
              configurable: true,
              value: { writeText: async text => { window.copiedPanel = text; } }
            }) && true
            """);
        await ClickAndCheckFeedbackAsync("Copiado", retryOnSuccess: true);
        Assert.True(await panel.EvaluateAsync<bool>("el => !!window.copiedPanel && window.copiedPanel === el.querySelector('pre').textContent"));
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
            await ClickAndCheckFeedbackAsync("Copiado");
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
                await ClickAndCheckFeedbackAsync("Falhou");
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
