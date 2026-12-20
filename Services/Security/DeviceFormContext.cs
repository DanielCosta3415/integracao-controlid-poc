using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;

namespace Integracao.ControlID.PoC.Services.Security;

internal sealed class DeviceFormContext : IAntiforgeryAdditionalDataProvider
{
    private const string Key = "ControlID_DeviceFormContext";
    internal const string VersionKey = "ControlID_FormVersion";
    internal readonly record struct Submission(int Version, string Reference);

    // O mesmo endereço pode receber uma nova sessão. Não reutilize o token do equipamento.
    internal static void Renew(ISession session) => session.SetString(Key, Guid.NewGuid().ToString("N"));

    internal static void EnsureInitialized(ISession session)
    {
        if (!session.TryGetValue(Key, out _))
            Renew(session);
    }

    public string GetAdditionalData(HttpContext context)
    {
        var session = context.Features.Get<ISessionFeature>()?.Session;
        var version = session?.GetInt32(VersionKey) ?? 0;
        return $"{session?.GetString(Key)}:{version:X8}:{Guid.NewGuid():N}";
    }

    public bool ValidateAdditionalData(HttpContext context, string additionalData)
    {
        // Sair da conta local continua exigindo o token antifalsificação normal.
        var route = context.Request.RouteValues;
        if (string.Equals(route["controller"] as string, "Auth", StringComparison.Ordinal)
            && string.Equals(route["action"] as string, "LocalLogout", StringComparison.Ordinal))
            return true;

        var generation = context.Session.GetString(Key) ?? string.Empty;
        var parts = additionalData.Split(':', 3);
        if (parts.Length != 3 || parts[0] != generation ||
            !int.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var version) ||
            !Guid.TryParseExact(parts[2], "N", out var reference))
            return false;

        context.Items[typeof(SingleSubmissionAttribute)] = new Submission(version, reference.ToString("N"));
        return true;
    }
}
