using Microsoft.Playwright;

namespace Integracao.ControlID.PoC.E2E;

public sealed partial class CriticalJourneysTests
{
    private static async Task AssertMenuWithoutSearchAsync(IPage page)
    {
        const string path = "/e2e/menu-only";
        await page.RouteAsync(new Uri(new Uri(page.Url), path).AbsoluteUri, route => route.FulfillAsync(new()
        {
            ContentType = "text/html; charset=utf-8",
            Body = """
                <!doctype html><html lang="pt-BR"><title>Menu</title>
                <main><h1>Menu</h1>
                  <details data-topnav-menu>
                    <summary data-topnav-summary>Menu</summary>
                    <div data-topnav-panel><a href="#perfil">Perfil</a></div>
                  </details>
                  <button data-sidebar-toggle>Abrir barra</button>
                  <button data-sidebar-close>Fechar barra</button>
                </main>
                <script src="/js/site.js"></script></html>
                """
        }));
        await GoToExpectedPageAsync(page, path);
        var summary = page.Locator("summary");
        await summary.PressAsync("Enter");
        await Assertions.Expect(summary).ToHaveAttributeAsync("aria-expanded", "true");
        // An adopted element keeps its original window's prototype chain.
        await page.EvaluateAsync("""
            () => {
              const frame = document.body.appendChild(document.createElement("iframe"));
              const button = frame.contentDocument.createElement("button");
              document.body.appendChild(button);
              try {
                button.click();
              } finally {
                button.remove();
                frame.remove();
              }
            }
            """);
        await Assertions.Expect(summary).ToHaveAttributeAsync("aria-expanded", "false");
        await summary.PressAsync("Enter");
        await Assertions.Expect(summary).ToHaveAttributeAsync("aria-expanded", "true");
        await summary.PressAsync("Tab");
        var link = page.GetByRole(AriaRole.Link);
        await Assertions.Expect(link).ToBeFocusedAsync();
        await link.PressAsync("Escape");
        await Assertions.Expect(summary).ToBeFocusedAsync();
        await Assertions.Expect(summary).ToHaveAttributeAsync("aria-expanded", "false");
        var body = page.Locator("body");
        await page.Locator("[data-sidebar-toggle]").ClickAsync();
        Assert.True(await body.EvaluateAsync<bool>("body => body.classList.contains('sidebar-open')"));
        await page.Locator("[data-sidebar-close]").ClickAsync();
        Assert.False(await body.EvaluateAsync<bool>("body => body.classList.contains('sidebar-open')"));
    }

    private static async Task AssertLegacyControlsAsync(IPage page, Func<Task> captureAsync)
    {
        await AssertMenuWithoutSearchAsync(page);
        await captureAsync();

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
                  <div id="moduleSearchResults"></div>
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
        await group.FocusAsync();
        await Assertions.Expect(page.Locator("#moduleSearchResults")).ToHaveAttributeAsync("aria-hidden", "true");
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

        await captureAsync();
        await AssertPartialShellAsync(page);
    }

    private static async Task AssertPartialShellAsync(IPage page)
    {
        // Synthetic legacy shell only, after the Razor snapshots have been collected.
        const string path = "/e2e/partial-shell";
        await page.RouteAsync(new Uri(new Uri(page.Url), path).AbsoluteUri, route => route.FulfillAsync(new()
        {
            ContentType = "text/html; charset=utf-8",
            Body = """
                <!doctype html><html lang="pt-BR"><title>Shell E2E</title>
                <main class="app-content"><h1>Shell E2E</h1>
                  <details data-topnav-menu><summary>Menu</summary>Conteúdo</details>
                  <a data-search-entry data-module-key="" href="#perfil">Perfil</a>
                  <a data-search-entry data-module-key="extra" data-module-tags="extra"></a>
                  <a data-search-entry data-module-key="missing-url" data-module-label="Arquivo"><span class="app-nav-link__icon">AR</span></a>
                  <a data-module-key="obsolete" href="#perfil">Antigo</a>
                  <button data-favorite-toggle>Sem chave</button>
                  <button data-favorite-toggle data-module-key="#perfil" hidden></button>
                  <div id="favoriteModules"></div><div id="recentModules"></div>
                  <input id="moduleSearchInput" aria-label="Busca"><div id="moduleSearchResults" hidden></div>
                  <section id="perfil"><h2>Perfil</h2><button data-confirm></button></section>
                  <section>
                    <button id="unnamed"></button>
                    <table class="table"><caption>Itens</caption><tr><td>1</td></tr></table>
                  </section>
                  <div class="alert alert-warning" role="status" aria-live="off" aria-atomic="false">Anterior</div>
                  <input type="file" multiple data-max-files="" aria-label="Arquivos">
                  <button data-copy-target="">Sem destino</button>
                  <pre id="empty"></pre><button data-copy-target="empty">Copiar</button>
                  <form method="post" action="/e2e/save" data-pending-label><button type="submit">Salvar</button></form>
                  <form method="post" action="/e2e/save" data-pending-label><input name="item" aria-label="Item"></form>
                  <form method="post" action="/e2e/progress" data-upload-progress>
                    <button type="submit">Enviar</button><span data-upload-status-text></span>
                  </form>
                </main>
                <script src="/js/site-forms.js"></script><script src="/js/site.js"></script>
                <script src="/js/site-content.js"></script></html>
                """
        }));
        await GoToExpectedPageAsync(page, path);
        var menu = page.Locator("summary");
        await menu.PressAsync("Enter");
        await Assertions.Expect(page.Locator("details")).ToHaveJSPropertyAsync("open", true);
        await menu.PressAsync("Escape");
        await Assertions.Expect(page.Locator("details")).ToHaveJSPropertyAsync("open", false);
        await Assertions.Expect(menu).ToBeFocusedAsync();
        Assert.Null(await page.Locator("#unnamed").GetAttributeAsync("aria-label"));
        await Assertions.Expect(page.Locator("table")).ToHaveAccessibleNameAsync("Tabela operacional 1");
        await Assertions.Expect(page.Locator(".table-responsive > table > caption")).ToHaveTextAsync("Itens");
        var alert = page.GetByRole(AriaRole.Status);
        await Assertions.Expect(alert).ToHaveAttributeAsync("aria-live", "off");
        await Assertions.Expect(alert).ToHaveAttributeAsync("aria-atomic", "false");
        var confirm = page.Locator("[data-confirm]");
        await Assertions.Expect(confirm).ToHaveAccessibleNameAsync("button em Perfil");
        string? message = null;
        Task dismissal = Task.CompletedTask;
        void Dismiss(object? sender, IDialog dialog)
        {
            message = dialog.Message;
            dismissal = dialog.DismissAsync();
        }

        page.Dialog += Dismiss;
        try
        {
            await confirm.PressAsync("Enter");
            await dismissal;
            Assert.Equal("Confirmar operação?", message);
            await Assertions.Expect(confirm).ToBeFocusedAsync();
        }
        finally
        {
            page.Dialog -= Dismiss;
        }

        await page.GetByText("Sem chave").ClickAsync();
        await Assertions.Expect(page.Locator("#favoriteModules a")).ToHaveCountAsync(0);
        var favorite = page.GetByRole(AriaRole.Button, new() { Name = "Favorito: módulo" });
        await favorite.ClickAsync();
        await Assertions.Expect(page.Locator("#favoriteModules a span")).ToHaveTextAsync("PO");
        await page.GetByText("Antigo", new() { Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator("#recentModules a")).ToHaveCountAsync(0);
        await page.Locator("a[data-search-entry][href]").ClickAsync();
        await Assertions.Expect(page.Locator("#recentModules a")).ToHaveAccessibleNameAsync("Perfil no grupo Módulos");

        var search = page.Locator("#moduleSearchInput");
        // Blur without another focusin; the pending debounce must not reopen the list.
        await search.FocusAsync();
        await search.EvaluateAsync("""
            async input => {
              input.value = "perfil";
              input.dispatchEvent(new InputEvent("input", { bubbles: true }));
              input.blur();
              await new Promise(resolve => setTimeout(resolve, 200));
            }
            """);
        await Assertions.Expect(search).Not.ToBeFocusedAsync();
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(page.Locator("#moduleSearchResults")).ToBeHiddenAsync();
        await search.FillAsync("extra");
        await search.PressAsync("ArrowDown");
        var option = page.Locator("#moduleSearchResults .command-result");
        await Assertions.Expect(option).ToHaveAttributeAsync("data-module-key", "extra");
        await Assertions.Expect(option.Locator("strong")).ToHaveTextAsync("");
        await Assertions.Expect(option.Locator("small")).ToHaveTextAsync("Módulos");
        await search.FillAsync("arquivo");
        await search.PressAsync("Home");
        await Assertions.Expect(option).ToHaveAttributeAsync("href", "#");
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-activedescendant", "moduleSearchOption-0");
        // A document-level click has no element target and must not dismiss the search.
        await page.EvaluateAsync("() => document.dispatchEvent(new MouseEvent('click'))");
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-expanded", "true");
        await search.FillAsync("i");
        await search.PressAsync("End");
        await Assertions.Expect(option).ToHaveCountAsync(2);
        await Assertions.Expect(option.Last).ToHaveAttributeAsync("aria-selected", "true");
        // A bubbling event from text has no closest option; preserve keyboard selection.
        await option.First.EvaluateAsync("""
            link => {
              const text = document.createTreeWalker(link, NodeFilter.SHOW_TEXT).nextNode();
              text.dispatchEvent(new MouseEvent("mouseover", { bubbles: true }));
            }
            """);
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-activedescendant", "moduleSearchOption-1");
        await option.First.EvaluateAsync("""
            link => {
              link.dataset.searchResultIndex = "invalid";
              link.dispatchEvent(new MouseEvent("mouseover", { bubbles: true }));
              link.dataset.searchResultIndex = "0";
            }
            """);
        await Assertions.Expect(option.Last).ToHaveAttributeAsync("aria-selected", "true");
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-activedescendant", "moduleSearchOption-1");
        await search.FillAsync("arquivo");
        await search.PressAsync("Home");
        await Assertions.Expect(option).ToHaveCountAsync(1);
        // A result can disappear before the delegated mouseover reaches the list.
        await Assertions.Expect(search).ToHaveAttributeAsync("aria-activedescendant", "moduleSearchOption-0");
        await Assertions.Expect(option).ToHaveAttributeAsync("aria-selected", "true");
        await option.EvaluateAsync("""
            link => {
              link.addEventListener("mouseover", () => link.remove(), { once: true });
              link.dispatchEvent(new MouseEvent("mouseover", { bubbles: true }));
            }
            """);
        await Assertions.Expect(option).ToHaveCountAsync(0);
        Assert.Null(await search.GetAttributeAsync("aria-activedescendant"));
        await search.PressAsync("Escape");
        await AssertSyntheticCopyRaceAsync(page);
        await AssertSyntheticFormsAsync(page);
    }

    private static async Task AssertSyntheticCopyRaceAsync(IPage page)
    {
        await page.EvaluateAsync("""
            () => {
              window.writes = [];
              Object.defineProperty(navigator, "clipboard", {
                configurable: true,
                value: { writeText: text => new Promise((resolve, reject) => window.writes.push({ text, resolve, reject })) }
              });
            }
            """);
        var missing = page.Locator("[data-copy-target='']");
        await missing.ClickAsync();
        await Assertions.Expect(missing).ToHaveTextAsync("Sem destino");
        Assert.Equal(0, await page.EvaluateAsync<int>("window.writes.length"));

        var copy = page.Locator("[data-copy-target=empty]");
        await copy.ClickAsync();
        await page.Locator("#empty").EvaluateAsync("el => el.textContent = 'Novo'");
        await copy.ClickAsync();
        await copy.ClickAsync();
        Assert.Equal(new[] { "", "Novo", "Novo" }, await page.EvaluateAsync<string[]>("window.writes.map(w => w.text)"));
        // Resolve competing writes in one browser task, before the feedback timer can fire.
        var labels = await copy.EvaluateAsync<string[]>("""
            async button => {
              const labels = [];
              window.writes[2].resolve();
              await Promise.resolve();
              labels.push(button.textContent);
              window.writes[1].reject(new Error("Denied"));
              await Promise.resolve();
              labels.push(button.textContent);
              button.click();
              window.writes[3].reject(new Error("Denied"));
              await Promise.resolve();
              labels.push(button.textContent);
              window.writes[0].resolve();
              await Promise.resolve();
              labels.push(button.textContent);
              return labels;
            }
            """);
        Assert.Equal(new[] { "Copiado", "Copiado", "Falhou", "Falhou" }, labels);
        await Assertions.Expect(copy).ToHaveTextAsync("Copiar");
    }

    private static async Task AssertSyntheticFormsAsync(IPage page)
    {
        var files = page.GetByLabel("Arquivos", new() { Exact = true });
        await files.SetInputFilesAsync(new[]
        {
            new FilePayload { Name = "a.txt", MimeType = "text/plain", Buffer = [1] },
            new FilePayload { Name = "b.txt", MimeType = "text/plain", Buffer = [2] }
        });
        Assert.True(await files.EvaluateAsync<bool>("el => el.files.length === 2 && el.checkValidity()"));
        // Switching a legacy field from local files to a URL must clear the file-count error.
        await files.EvaluateAsync("""
            el => {
              el.dataset.maxFiles = "1";
              el.dispatchEvent(new Event("change"));
            }
            """);
        await Assertions.Expect(files).ToHaveJSPropertyAsync("validationMessage", "Selecione no máximo 1 arquivos.");
        await files.EvaluateAsync("""
            el => {
              el.type = "url";
              el.value = new URL("/e2e/file", location.href).href;
              el.dispatchEvent(new Event("change"));
            }
            """);
        Assert.True(await files.EvaluateAsync<bool>("el => el.files === null && el.checkValidity()"));

        var save = new Uri(new Uri(page.Url), "/e2e/save").AbsoluteUri;
        await page.RouteAsync(save, route => route.FulfillAsync(new() { Status = 204 }));
        var button = page.GetByText("Salvar", new() { Exact = true });
        var form = page.Locator("form[data-pending-label]").First;
        await Assertions.Expect(button).ToBeEnabledAsync();
        var response = await page.RunAndWaitForResponseAsync(() => form.EvaluateAsync("el => el.requestSubmit()"), save);
        Assert.Equal("POST", response.Request.Method);
        await Assertions.Expect(form).ToHaveAttributeAsync("aria-busy", "true");
        await Assertions.Expect(form.Locator("button")).ToBeDisabledAsync();
        await Assertions.Expect(form.Locator("button")).ToHaveTextAsync("Processando...");
        var field = page.Locator("input[name=item]");
        await field.FillAsync("teste");
        var implicitResponse = await page.RunAndWaitForResponseAsync(() => field.PressAsync("Enter"), save);
        Assert.Equal("item=teste", implicitResponse.Request.PostData);
        await Assertions.Expect(page.Locator("form[data-pending-label]").Last).ToHaveAttributeAsync("aria-busy", "true");
        await Assertions.Expect(field).ToHaveValueAsync("teste");

        var progress = new Uri(new Uri(page.Url), "/e2e/progress").AbsoluteUri;
        const string success = """<div id="adModeFeedback" data-upload-response data-outcome="success"><div class="alert">OK</div></div>""";
        await page.RouteAsync(progress, route => route.FulfillAsync(new()
        {
            Status = 200,
            Body = success
        }), new() { Times = 1 });
        var upload = page.Locator("[data-upload-progress] button");
        var result = await page.RunAndWaitForResponseAsync(() => upload.ClickAsync(), progress);
        Assert.Null(await result.HeaderValueAsync("Content-Type"));
        await Assertions.Expect(page.Locator("[data-upload-status-text]")).ToContainTextAsync("Resposta inesperada");
        await Assertions.Expect(upload).Not.ToHaveAttributeAsync("aria-disabled", "true");

        // Without a final URL, even a valid success fragment must not be trusted.
        await page.RouteAsync(progress, route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = success
        }));
        await page.EvaluateAsync("""
            () => {
              const send = XMLHttpRequest.prototype.send;
              XMLHttpRequest.prototype.send = function (body) {
                XMLHttpRequest.prototype.send = send;
                Object.defineProperty(this, "responseURL", { value: "" });
                return send.call(this, body);
              };
            }
            """);
        await page.RunAndWaitForResponseAsync(() => upload.ClickAsync(), progress);
        var status = page.Locator("[data-upload-status-text]");
        await Assertions.Expect(status).ToContainTextAsync("Resposta inesperada");
        await Assertions.Expect(upload).Not.ToHaveAttributeAsync("aria-disabled", "true");
        await upload.ClickAsync();
        await Assertions.Expect(status).ToHaveTextAsync("OK");
    }
}
