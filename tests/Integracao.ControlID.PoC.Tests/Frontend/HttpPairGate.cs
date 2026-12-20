using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace Integracao.ControlID.PoC.Tests.Frontend;

// Sincroniza duas chegadas ao TestServer antes do MVC, sem bloquear uma thread.
internal sealed class HttpPairGate(string path) : IStartupFilter
{
    private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrivals;

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, proceed) =>
        {
            if (context.Request.Path == path)
            {
                if (Interlocked.Increment(ref _arrivals) == 2)
                    _both.TrySetResult();
                await _both.Task.WaitAsync(TimeSpan.FromSeconds(10), context.RequestAborted);
            }
            await proceed(context);
        });
        next(app);
    };
}
