using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;

namespace Integracao.ControlID.PoC.Services.Security;

internal sealed class DeviceFormContext : IAntiforgeryAdditionalDataProvider
{
    private const string Key = "ControlID_DeviceFormContext";

    // O mesmo endereço pode receber uma nova sessão. Não reutilize o token do equipamento.
    internal static void Renew(ISession session) => session.SetString(Key, Guid.NewGuid().ToString("N"));

    public string GetAdditionalData(HttpContext context) =>
        context.Features.Get<ISessionFeature>()?.Session.GetString(Key) ?? string.Empty;

    public bool ValidateAdditionalData(HttpContext context, string additionalData)
    {
        // Sair da conta local continua exigindo o token antifalsificação normal.
        var route = context.Request.RouteValues;
        if (string.Equals(route["controller"] as string, "Auth", StringComparison.Ordinal)
            && string.Equals(route["action"] as string, "LocalLogout", StringComparison.Ordinal))
            return true;

        return string.Equals(additionalData, GetAdditionalData(context), StringComparison.Ordinal);
    }
}
