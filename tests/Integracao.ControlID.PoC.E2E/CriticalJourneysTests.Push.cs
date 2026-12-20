using System.Net;
using System.Net.Http.Json;
using Microsoft.Playwright;

namespace Integracao.ControlID.PoC.E2E;

public sealed partial class CriticalJourneysTests
{
    private const string PushPayload = """{"fixture":"restart"}""";
    private const string PushPoll = "/push?device_id=restart-fixture";
    private const string CommandHeader = "X-ControlID-Command-Id";

    [Fact(Timeout = 150_000)]
    public async Task Push_restart_preserves_uncertain_delivery_and_late_confirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var environment = await E2EEnvironment.StartAsync(ct, pushFixture: true);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        var page = await browser.NewPageAsync(new() { BaseURL = environment.AppUrl.ToString() });
        var (row, id) = await EnqueuePushAsync(page);
        using var client = PushClient(environment.AppUrl);
        using var delivery = await client.GetAsync(PushPoll, ct);
        await AssertDeliveryAsync(delivery, id, ct);

        async Task RestartAndCheck(string status, string label)
        {
            await environment.RestartAppAsync(ct);
            using var empty = await client.GetAsync(PushPoll, ct);
            await AssertEmptyPollAsync(empty, ct);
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

    [Fact(Timeout = 150_000)]
    public async Task Push_two_servers_share_one_delivery_and_one_immutable_result()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var environment = await E2EEnvironment.StartAsync(ct, pushFixture: true);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        var page = await browser.NewPageAsync(new() { BaseURL = environment.AppUrl.ToString() });
        var (row, id) = await EnqueuePushAsync(page);
        using var first = PushClient(environment.AppUrl);
        using var second = PushClient(await environment.StartPeerAsync(ct));
        var polls = await Task.WhenAll(first.GetAsync(PushPoll, ct), second.GetAsync(PushPoll, ct));
        using var left = polls[0];
        using var right = polls[1];
        await AssertDeliveryAsync(Assert.Single(polls, r => r.Headers.Contains(CommandHeader)), id, ct);
        await AssertEmptyPollAsync(Assert.Single(polls, r => !r.Headers.Contains(CommandHeader)), ct);

        var result = $"/result?device_id=restart-fixture&command_id={id}&status=";
        var reports = await Task.WhenAll(
            first.PostAsJsonAsync(result + "completed", new { ok = true }, ct),
            second.PostAsJsonAsync(result + "failed", new { ok = false }, ct));
        using var successReport = reports[0];
        using var failureReport = reports[1];
        Assert.Single(reports, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(reports, r => r.StatusCode == HttpStatusCode.Conflict);
        var completed = successReport.StatusCode == HttpStatusCode.OK;
        var winner = completed ? "completed" : "failed";
        await environment.RestartAppAsync(ct);
        foreach (var server in new[] { first, second })
        {
            using var replay = await server.PostAsJsonAsync(result + winner, new { ok = completed }, ct);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            using var altered = await server.PostAsJsonAsync(result + winner, new { ok = !completed }, ct);
            Assert.Equal(HttpStatusCode.Conflict, altered.StatusCode);
            using var empty = await server.GetAsync(PushPoll, ct);
            await AssertEmptyPollAsync(empty, ct);
        }
        await page.ReloadAsync();
        await Assertions.Expect(row).ToHaveCountAsync(1);
        await Assertions.Expect(row).ToContainTextAsync(id.ToString());
        await Assertions.Expect(row.Locator("td").Nth(3)).ToHaveTextAsync(winner);
    }

    private static async Task<(ILocator Row, Guid Id)> EnqueuePushAsync(IPage page)
    {
        await BootstrapLocalAdministratorAsync(page);
        await page.GotoAsync("/PushCenter");
        var form = page.Locator("form[action='/PushCenter/Queue']");
        Assert.Null(await form.Locator("[name='QueueCommand.UserId']").GetAttributeAsync("data-val-required"));
        await form.Locator("[name='QueueCommand.DeviceId']").FillAsync("restart-fixture");
        await form.Locator("[name='QueueCommand.CommandType']").FillAsync("custom");
        await form.Locator("textarea").FillAsync(PushPayload);
        await form.Locator("button[type=submit]").ClickAsync();
        var row = page.Locator("table tbody tr");
        await Assertions.Expect(row).ToContainTextAsync("queued");
        await Assertions.Expect(page.Locator(".entity-overview__item").Filter(new() { HasText = "Na fila" })
            .Locator("strong")).ToHaveTextAsync("1");
        return (row, Guid.Parse(await row.Locator("td").First.InnerTextAsync()));
    }

    private static HttpClient PushClient(Uri url) =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = url };

    private static async Task AssertDeliveryAsync(HttpResponseMessage delivery, Guid id, CancellationToken ct)
    {
        Assert.Equal(HttpStatusCode.OK, delivery.StatusCode);
        Assert.Equal(id.ToString(), Assert.Single(delivery.Headers.GetValues(CommandHeader)));
        Assert.Equal(PushPayload, await delivery.Content.ReadAsStringAsync(ct));
    }

    private static async Task AssertEmptyPollAsync(HttpResponseMessage empty, CancellationToken ct)
    {
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.False(empty.Headers.Contains(CommandHeader));
        Assert.Equal("{}", await empty.Content.ReadAsStringAsync(ct));
    }
}
