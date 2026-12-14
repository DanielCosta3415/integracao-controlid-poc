using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Navigation;
using Integracao.ControlID.PoC.Services.Push;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Home;
using Integracao.ControlID.PoC.ViewModels.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class HomeControllerPerformanceTests
{
    [Theory]
    [InlineData("DEVICE.LOCAL", true, true)]
    [InlineData("other.local", true, false)]
    [InlineData("other.local", false, true)]
    public async Task ConnectToDevice_InvalidatesSessionOnlyOnSuccessfulOriginSwitch(
        string host, bool identified, bool retainsSession)
    {
        const string originalAddress = "http://device.local";
        var originalToken = Guid.NewGuid().ToString("N");
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<ISessionFeature>(new TestSessionFeature());
        httpContext.Session.SetString("ControlID_DeviceAddress", originalAddress);
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueJson(identified ? "{\"serial\":\"synthetic-serial\"}" : "{}");
        var officialApi = OfficialApiTestFactory.Create(httpContext, handler);
        officialApi.SetDeviceSession(originalAddress, originalToken);
        var navigationCatalog = new NavigationCatalogService();
        var controller = new HomeController(
            NullLogger<HomeController>.Instance,
            officialApi,
            new ControlIdSystemClient(officialApi),
            new OfficialApiCatalogService(),
            monitorEventRepository: null!,
            pushCommandRepository: null!,
            navigationCatalog,
            new PageShellService(navigationCatalog, new ControlIdInputSanitizer()))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            TempData = new TempDataDictionary(httpContext, new DictionaryTempDataProvider())
        };
        controller.Url = new StaticUrlHelper(controller.ControllerContext);

        await controller.ConnectToDevice(new ConnectionPanelViewModel { Host = host, Scheme = "http", Port = 80 });
        var result = await officialApi.InvokeAsync("session-is-valid", cancellationToken: TestContext.Current.CancellationToken);
        if (!retainsSession)
        {
            var directResult = await officialApi.InvokeDirectAsync(
                "session-is-valid", "http://other.local", originalToken, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(directResult.Success);
        }

        Assert.Equal(retainsSession, result.Success);
        Assert.Equal(retainsSession ? originalAddress : "http://other.local", officialApi.GetDeviceAddress());
        Assert.Equal(retainsSession ? originalToken : null, httpContext.Session.GetString("ControlID_SessionString"));
        Assert.Equal(retainsSession ? 2 : 1, handler.Requests.Count);
        Assert.DoesNotContain(originalToken, handler.Requests[0].Url, StringComparison.Ordinal);
        if (retainsSession)
            Assert.Contains("session=" + originalToken, handler.Requests[1].Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Index_UsesBoundedReadModelsAndPublishesDashboardServerTiming()
    {
        using var database = new SqliteTestDatabase();
        SeedDashboardData(database, eventCount: 525, commandCount: 525, pendingCount: 12);
        database.Context.ChangeTracker.Clear();
        var controller = CreateController(database);

        var result = await controller.Index();

        var view = Assert.IsType<ViewResult>(result);
        var model = Assert.IsType<HomeDashboardViewModel>(view.Model);
        Assert.Equal(525, model.RecentEventCount);
        Assert.Equal(12, model.PendingPushCount);
        Assert.True(model.RecentActivities.Count <= 6);
        Assert.Contains("dashboard-local-metrics;dur=", controller.Response.Headers["Server-Timing"].ToString());
        Assert.Empty(database.Context.ChangeTracker.Entries<MonitorEventLocal>());
        Assert.Empty(database.Context.ChangeTracker.Entries<PushCommandLocal>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Index_UnavailableDatabaseKeepsNavigationAndPriorFeedback(bool hasFeedback)
    {
        using var database = new SqliteTestDatabase();
        using var controller = CreateController(database);
        if (hasFeedback)
        {
            controller.TempData["StatusMessage"] = "Falha de conexão";
            controller.TempData["StatusType"] = "danger";
        }
        // Closing the private in-memory connection discards only this fixture's schema.
        database.Connection.Close();
        var view = Assert.IsType<ViewResult>(await controller.Index());
        var model = Assert.IsType<HomeDashboardViewModel>(view.Model);
        Assert.NotEmpty(model.FeaturedModules);
        Assert.Equal(hasFeedback ? "danger" : "warning", model.StatusType);
        Assert.Contains(hasFeedback ? "Falha de conexão" : "métricas locais", model.StatusMessage);
        Assert.Contains("dashboard-local-metrics;dur=", controller.Response.Headers["Server-Timing"].ToString());
    }

    private static HomeController CreateController(SqliteTestDatabase database)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<ISessionFeature>(new TestSessionFeature { Session = new TestSession() });
        httpContext.Request.Path = "/";

        var navigationCatalog = new NavigationCatalogService();
        var controller = new HomeController(
            NullLogger<HomeController>.Instance,
            OfficialApiTestFactory.Create(httpContext, new RecordingHttpMessageHandler()),
            systemClient: null!,
            new OfficialApiCatalogService(),
            new MonitorEventRepository(database.Context, NullLogger<MonitorEventRepository>.Instance),
            new PushCommandRepository(database.Context, NullLogger<PushCommandRepository>.Instance),
            navigationCatalog,
            new PageShellService(navigationCatalog, new ControlIdInputSanitizer()))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            },
            TempData = new TempDataDictionary(httpContext, new DictionaryTempDataProvider())
        };
        controller.Url = new StaticUrlHelper(controller.ControllerContext);

        return controller;
    }

    private static void SeedDashboardData(
        SqliteTestDatabase database,
        int eventCount,
        int commandCount,
        int pendingCount)
    {
        var now = DateTime.UtcNow;

        for (var index = 0; index < eventCount; index++)
        {
            database.Context.MonitorEvents.Add(new MonitorEventLocal
            {
                EventId = Guid.NewGuid(),
                EventType = "access",
                RawJson = "{\"event\":\"access\"}",
                Payload = "{\"event\":\"access\"}",
                Status = "received",
                ReceivedAt = now.AddSeconds(-index),
                CreatedAt = now.AddSeconds(-index)
            });
        }

        for (var index = 0; index < commandCount; index++)
        {
            database.Context.PushCommands.Add(new PushCommandLocal
            {
                CommandId = Guid.NewGuid(),
                CommandType = "custom",
                DeviceId = "device-1",
                UserId = string.Empty,
                Payload = "{\"type\":\"custom\"}",
                RawJson = "{\"type\":\"custom\"}",
                Status = index < pendingCount ? PushCommandStatuses.Queued : PushCommandStatuses.Completed,
                ReceivedAt = now.AddSeconds(-index),
                CreatedAt = now.AddSeconds(-index)
            });
        }

        database.Context.SaveChanges();
    }
}
