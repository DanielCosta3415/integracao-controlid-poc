extern alias ControlIdDeviceStub;

using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using StubDeviceProfile = ControlIdDeviceStub::StubDeviceProfile;
using StubExportFixture = ControlIdDeviceStub::StubExportFixture;
using StubRequestStatistics = ControlIdDeviceStub::StubRequestStatistics;
using StubRuntimeState = ControlIdDeviceStub::StubRuntimeState;
using StubScenario = ControlIdDeviceStub::StubScenario;
using StubScenarioResponder = ControlIdDeviceStub::StubScenarioResponder;

namespace Integracao.ControlID.PoC.Tests.Tools;

public sealed class ControlIdDeviceStubScenarioTests
{
    [Theory]
    [InlineData("slow")]
    [InlineData("timeout")]
    [InlineData("rate-limited")]
    [InlineData("invalid-json")]
    [InlineData("oversized-response")]
    [InlineData("network-drop")]
    public void Create_accepts_documented_scenarios(string name)
    {
        var scenario = StubScenario.Create(name, 25, "/load_objects.fcgi", 2_000_000);

        Assert.Equal(name, scenario.Name);
        Assert.Equal(25, scenario.DelayMs);
        Assert.Equal("/load_objects.fcgi", scenario.Endpoint);
        Assert.True(scenario.AppliesTo("/load_objects.fcgi"));
        Assert.False(scenario.AppliesTo("/login.fcgi"));
    }

    [Fact]
    public void Create_rejects_unknown_scenario()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => StubScenario.Create("unknown", null, null, null));
    }

    [Fact]
    public void Reset_builds_deterministic_dataset_and_profile()
    {
        var runtime = new StubRuntimeState();
        runtime.Reset(100, "idflex");

        var payload = new JsonObject
        {
            ["object"] = "users",
            ["limit"] = 101,
            ["offset"] = 0
        };
        var response = runtime.Device.LoadObjects(payload);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(response));

        Assert.Equal(100, document.RootElement.GetProperty("users").GetArrayLength());
        Assert.Equal("idflex", runtime.Profile.Name);
        Assert.Equal(100, runtime.DatasetSize);
    }

    [Fact]
    public void Statistics_are_safe_under_concurrent_updates()
    {
        var statistics = new StubRequestStatistics();

        Parallel.For(0, 1_000, index => statistics.Record(TimeSpan.FromMilliseconds(index % 10)));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(statistics.Snapshot()));

        Assert.Equal(1_000, document.RootElement.GetProperty("count").GetInt64());
        Assert.Equal(4.5, document.RootElement.GetProperty("average_ms").GetDouble());
        Assert.Equal(9, document.RootElement.GetProperty("max_ms").GetDouble());
    }

    [Fact]
    public void Concurrent_snapshots_never_mix_durations_from_different_samples()
    {
        var statistics = new StubRequestStatistics();
        Parallel.For(0, 256, _ =>
        {
            statistics.Record(TimeSpan.FromMilliseconds(7));
            var sample = JsonSerializer.SerializeToElement(statistics.Snapshot());
            Assert.Equal(7, sample.GetProperty("average_ms").GetDouble());
            Assert.Equal(7, sample.GetProperty("max_ms").GetDouble());
        });
    }

    [Fact]
    public void LoadObjects_applies_official_comparison_filters_to_access_logs()
    {
        var runtime = new StubRuntimeState();
        var payload = JsonNode.Parse("""
            {
              "object": "access_logs",
              "where": {
                "access_logs": {
                  "event": 7,
                  "time": { ">=": 1712999999, "<": 1713000001 }
                }
              }
            }
            """);

        var response = runtime.Device.LoadObjects(payload);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(response));

        Assert.Single(document.RootElement.GetProperty("access_logs").EnumerateArray());
    }

    [Fact]
    public void LoadObjects_sorts_filtered_rows_before_projecting_and_paging()
    {
        var state = new StubRuntimeState().Device;
        state.CreateObjects(JsonNode.Parse("""
            {"object":"access_logs","values":[
                {"id":4,"time":1713000002,"event":7},
                {"id":8,"time":1713000001,"event":7},
                {"id":21,"time":1713000001,"event":7},
                {"id":7,"time":1713000003,"event":7},
                {"id":6,"time":1712999999,"event":7}
            ]}
            """));
        var query = JsonNode.Parse("""
            {"object":"access_logs","fields":["id"],"order":["time","descending","id"],
             "where":{"access_logs":{"time":{">=":1713000000,"<":1713000003}}},"offset":0,"limit":3}
            """)!;

        Assert.Equal("""{"access_logs":[{"id":1},{"id":21},{"id":8}]}""", JsonSerializer.Serialize(state.LoadObjects(query)));
        query["offset"] = 2;
        Assert.Equal("""{"access_logs":[{"id":8},{"id":4}]}""", JsonSerializer.Serialize(state.LoadObjects(query)));
        query["order"] = JsonNode.Parse("""["descending","time","ascending","id"]""");
        query["offset"] = 0;
        Assert.Equal("""{"access_logs":[{"id":4},{"id":8},{"id":21}]}""", JsonSerializer.Serialize(state.LoadObjects(query)));
    }

    [Theory]
    [InlineData("idbox", 4, false, false)]
    [InlineData("idblock-next", 0, true, false)]
    [InlineData("iduhf", 1, false, false)]
    [InlineData("idface-max", 1, false, true)]
    public void Synthetic_profiles_expose_bounded_capabilities(string name, int doors, bool catra, bool gpio)
    {
        var profile = StubDeviceProfile.Resolve(name);
        Assert.Equal("synthetic", profile.Evidence);
        Assert.Equal(doors, profile.DoorCount);
        Assert.Equal(doors > 0, profile.Supports("/door_state.fcgi"));
        Assert.Equal(catra, profile.Supports("/get_catra_info.fcgi"));
        Assert.Equal(gpio, profile.Supports("/gpio_state.fcgi"));
    }

    [Fact]
    public void Export_fixture_is_a_zip_with_readable_synthetic_csv_entries()
    {
        using var stream = new MemoryStream(StubExportFixture.Zip);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

        Assert.Collection(archive.Entries,
            entry => AssertEntry(entry, "users.csv", "id\n1\n"),
            entry => AssertEntry(entry, "cards.csv", "id,user_id\n1,1\n"));

        static void AssertEntry(ZipArchiveEntry entry, string name, string contents)
        {
            Assert.Equal(name, entry.FullName);
            using var reader = new StreamReader(entry.Open());
            Assert.Equal(contents, reader.ReadToEnd());
        }
    }

    [Fact]
    public void DestroyObjects_rebuilds_survivors_without_skipping_records()
    {
        var runtime = new StubRuntimeState();
        runtime.Reset(100, null);
        var destroy = JsonNode.Parse("""
            {
              "object": "users",
              "where": { "users": { "id": { "<": 51 } } }
            }
            """);

        runtime.Device.DestroyObjects(destroy);
        var response = runtime.Device.LoadObjects(JsonNode.Parse("""{"object":"users"}"""));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(response));
        var users = document.RootElement.GetProperty("users");

        Assert.Equal(50, users.GetArrayLength());
        Assert.Equal(51, users[0].GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task Session_expired_scenario_returns_invalid_session_contract()
    {
        var runtime = new StubRuntimeState();
        runtime.ConfigureScenario("session-expired");
        var context = new DefaultHttpContext
        {
            Response = { Body = new MemoryStream() }
        };
        context.RequestServices = new ServiceCollection()
            .AddLogging()
            .ConfigureHttpJsonOptions(static _ => { })
            .BuildServiceProvider();

        var result = await StubScenarioResponder.TryCreateAsync(context, runtime, "/session_is_valid.fcgi");

        Assert.NotNull(result);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(
            context.Response.Body,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(document.RootElement.GetProperty("session_is_valid").GetBoolean());
    }
}
