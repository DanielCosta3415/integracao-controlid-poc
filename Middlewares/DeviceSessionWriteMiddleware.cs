using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Middlewares;

[AttributeUsage(AttributeTargets.Method)]
public sealed class DeviceSessionWriteAttribute : Attribute;

public sealed class DeviceSessionWriteMiddleware(RequestDelegate next, IOptions<SessionOptions> options)
{
    // Número fixo de filas por instância: não reter cookies nem criar uma fila por valor recebido.
    private readonly ConcurrencyLimiter[] _gates = Enumerable.Range(0, 1024).Select(_ =>
        new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 1 })).ToArray();

    public async Task InvokeAsync(HttpContext context)
    {
        // Ordene o envio do formulário antes de carregar a sessão e validar o contexto do equipamento.
        var metadata = context.GetEndpoint()?.Metadata ?? EndpointMetadataCollection.Empty;
        if ((metadata.GetMetadata<DeviceSessionWriteAttribute>() == null &&
             metadata.GetMetadata<ValidateAntiForgeryTokenAttribute>() == null) ||
            !context.Request.Cookies.TryGetValue(options.Value.Cookie.Name!, out var cookie))
        {
            await next(context);
            return;
        }

        var gate = _gates[(uint)StringComparer.Ordinal.GetHashCode(cookie) % _gates.Length];
        using var lease = await gate.AcquireAsync(1, context.RequestAborted);
        if (!lease.IsAcquired)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync("Outra operação de sessão está em andamento. Aguarde e tente novamente.", context.RequestAborted);
            return;
        }
        await next(context);
    }
}
