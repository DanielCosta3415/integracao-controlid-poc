using System.Net;
using System.Net.Http.Json;
using Microsoft.Playwright;

namespace Integracao.ControlID.PoC.E2E;

public sealed partial class CriticalJourneysTests
{
    [Fact(Timeout = 150_000)]
    public async Task Push_restart_preserves_uncertain_delivery_and_late_confirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var environment = await E2EEnvironment.StartAsync(ct, pushFixture: true);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        var page = await browser.NewPageAsync(new() { BaseURL = environment.AppUrl.ToString() });
        await BootstrapLocalAdministratorAsync(page);
        await page.GotoAsync("/PushCenter");
        var form = page.Locator("form[action='/PushCenter/Queue']");
        Assert.Null(await form.Locator("[name='QueueCommand.UserId']").GetAttributeAsync("data-val-required"));
        await form.Locator("[name='QueueCommand.DeviceId']").FillAsync("restart-fixture");
        await form.Locator("[name='QueueCommand.CommandType']").FillAsync("custom");
        const string payload = """{"fixture":"restart"}""";
        await form.Locator("textarea").FillAsync(payload);
        await form.Locator("button[type=submit]").ClickAsync();
        var row = page.Locator("table tbody tr");
        await Assertions.Expect(row).ToContainTextAsync("queued");
        await Assertions.Expect(page.Locator(".entity-overview__item").Filter(new() { HasText = "Na fila" })
            .Locator("strong")).ToHaveTextAsync("1");
        var id = Guid.Parse(await row.Locator("td").First.InnerTextAsync());
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = environment.AppUrl
        };
        const string poll = "/push?device_id=restart-fixture";
        const string header = "X-ControlID-Command-Id";
        using var delivery = await client.GetAsync(poll, ct);
        Assert.Equal(HttpStatusCode.OK, delivery.StatusCode);
        Assert.Equal(id.ToString(), Assert.Single(delivery.Headers.GetValues(header)));
        Assert.Equal(payload, await delivery.Content.ReadAsStringAsync(ct));

        async Task RestartAndCheck(string status, string label)
        {
            await environment.RestartAppAsync(ct);
            using var empty = await client.GetAsync(poll, ct);
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
            Assert.False(empty.Headers.Contains(header));
            Assert.Equal("{}", await empty.Content.ReadAsStringAsync(ct));
            await page.GotoAsync("/PushCenter");
            await Assertions.Expect(row).ToHaveCountAsync(1);
            await Assertions.Expect(row).ToContainTextAsync(id.ToString());
            await Assertions.Expect(row).ToContainTextAsync(status);
            await Assertions.Expect(page.Locator(".entity-overview__item").Filter(new() { HasText = label })
                .Locator("strong")).ToHaveTextAsync("1");
        }

        await RestartAndCheck("delivery_uncertain", "Entrega incerta");
        var result = $"/result?device_id=restart-fixture&command_id={id}&status=";
        using var late = await client.PostAsJsonAsync(result + "completed", new { ok = true }, ct);
        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
        await RestartAndCheck("completed", "Concluídos");
        using var repeat = await client.PostAsJsonAsync(result + "completed", new { ok = true }, ct);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        using var conflict = await client.PostAsJsonAsync(result + "failed", new { ok = false }, ct);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        await page.ReloadAsync();
        await Assertions.Expect(row).ToContainTextAsync("completed");
    }
}
