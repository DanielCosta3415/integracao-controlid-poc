using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;

namespace Integracao.ControlID.PoC.Services.Security;

internal sealed class DeviceFormContext : IAntiforgeryAdditionalDataProvider
{
    private const string Key = "ControlID_DeviceFormContext";

    // O mesmo endereço pode receber uma nova sessão. Não reutilize o token do equipamento.
    internal static void Renew(ISession session) => session.SetString(Key, Guid.NewGuid().ToString("N"));

    internal static void EnsureInitialized(ISession session)
    {
        if (!session.TryGetValue(Key, out _))
            Renew(session);
    }

    public string GetAdditionalData(HttpContext context) =>
        $"{context.Features.Get<ISessionFeature>()?.Session.GetString(Key)}:{Guid.NewGuid():N}";

    public bool ValidateAdditionalData(HttpContext context, string additionalData)
    {
        // Sair da conta local continua exigindo o token antifalsificação normal.
        var route = context.Request.RouteValues;
        if (string.Equals(route["controller"] as string, "Auth", StringComparison.Ordinal)
            && string.Equals(route["action"] as string, "LocalLogout", StringComparison.Ordinal))
            return true;

        var generation = context.Session.GetString(Key) ?? string.Empty;
        if (!additionalData.StartsWith(generation + ":", StringComparison.Ordinal))
            return false;

        context.Items[typeof(SingleSubmissionAttribute)] = additionalData[(generation.Length + 1)..];
        return true;
    }
}
