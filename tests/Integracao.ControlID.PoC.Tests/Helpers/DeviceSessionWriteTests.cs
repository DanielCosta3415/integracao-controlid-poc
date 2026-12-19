using Integracao.ControlID.PoC.Middlewares;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Integracao.ControlID.PoC.Tests.Helpers;

public class DeviceSessionWriteTests
{
    private static DefaultHttpContext Request(bool write = true, bool cookie = true)
    {
        var context = new DefaultHttpContext();
        if (write)
            context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new DeviceSessionWriteAttribute()), "write"));
        if (cookie)
            context.Request.Headers.Cookie = "fixture=synthetic";
        return context;
    }

    private static DeviceSessionWriteMiddleware Create(RequestDelegate next)
    {
        var options = new SessionOptions();
        options.Cookie.Name = "fixture";
        return new DeviceSessionWriteMiddleware(next, Microsoft.Extensions.Options.Options.Create(options));
    }

    [Fact]
    public async Task DelayedValidation_CommitsBeforeNextLogin_WithoutBlockingReadsOrNewSessions()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var validation = Request();
        var login = Request();
        var state = "old";
        var middleware = Create(async context =>
        {
            if (context == validation)
            {
                await release.Task;
                state = "expired";
            }
            if (context == login)
            {
                Assert.Equal("expired", state);
                state = "new";
            }
        });
        var pending = middleware.InvokeAsync(validation);
        var aborted = Request();
        using var cancellation = new CancellationTokenSource();
        aborted.RequestAborted = cancellation.Token;
        var waiting = middleware.InvokeAsync(aborted);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var queued = middleware.InvokeAsync(login);
        try
        {
            Assert.False(queued.IsCompleted);
            await middleware.InvokeAsync(Request(write: false)).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            await middleware.InvokeAsync(Request(cookie: false)).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            var rejected = Request();
            await middleware.InvokeAsync(rejected).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(429, rejected.Response.StatusCode);
            Assert.Equal("no-store", rejected.Response.Headers.CacheControl);
        }
        finally
        {
            release.SetResult();
        }
        await Task.WhenAll(pending, queued).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal("new", state);
    }

    [Fact]
    public async Task FailedWrite_ReleasesTheSession()
    {
        var failing = Request();
        var middleware = Create(context => context == failing ? throw new InvalidOperationException() : Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(failing));
        await middleware.InvokeAsync(Request()).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }
}
