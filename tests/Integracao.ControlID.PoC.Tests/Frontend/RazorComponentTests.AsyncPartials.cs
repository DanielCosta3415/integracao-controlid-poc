using Integracao.ControlID.PoC.ViewModels.Users;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Fact]
    public async Task Directory_waits_for_header_and_preserves_markup_after_resuming()
    {
        var model = new UserListViewModel();
        var expected = await RenderAsync("Users/Index", model);
        var gate = new PartialGate();
        using var delayed = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<ICompositeViewEngine>(provider =>
                new DeferredEngine(provider.GetRequiredService<IOptions<MvcViewOptions>>(), gate))));
        var pending = RenderAsync("Users/Index", model, hostServices: delayed.Services);
        try
        {
            await Task.WhenAny(pending, gate.Entered.Task).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(gate.Entered.Task.IsCompletedSuccessfully);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            gate.Resume.TrySetResult();
        }
        Assert.Equal(expected, await pending);
    }

    private sealed class PartialGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class DeferredEngine(IOptions<MvcViewOptions> options, PartialGate gate) : ICompositeViewEngine
    {
        private readonly CompositeViewEngine _inner = new(options);
        public IReadOnlyList<IViewEngine> ViewEngines => _inner.ViewEngines;

        public ViewEngineResult GetView(string? executingFilePath, string viewPath, bool isMainPage) =>
            Wrap(_inner.GetView(executingFilePath, viewPath, isMainPage));

        public ViewEngineResult FindView(ActionContext context, string viewName, bool isMainPage) =>
            Wrap(_inner.FindView(context, viewName, isMainPage));

        private ViewEngineResult Wrap(ViewEngineResult result) =>
            result.View is { Path: "/Views/Shared/_AppPageHeader.cshtml" } view
                ? ViewEngineResult.Found(result.ViewName, new DeferredView(view, gate))
                : result;
    }

    private sealed class DeferredView(IView inner, PartialGate gate) : IView
    {
        public string Path => inner.Path;
        public async Task RenderAsync(ViewContext context)
        {
            gate.Entered.TrySetResult();
            await gate.Resume.Task;
            await inner.RenderAsync(context);
        }
    }
}
