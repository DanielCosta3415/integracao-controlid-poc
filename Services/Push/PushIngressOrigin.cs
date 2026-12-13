using System.Net;

namespace Integracao.ControlID.PoC.Services.Push;

internal static class PushIngressOrigin
{
    public static string? Resolve(HttpRequest request, IConfiguration? configuration)
    {
        var address = Normalize(request.HttpContext.Connection.RemoteIpAddress);
        if (address == null || configuration == null)
            return null;

        var entries = configuration.GetSection("Push:Origins").GetChildren().ToArray();
        var origin = entries
            .Where(entry => IPAddress.TryParse(entry["RemoteIp"], out var ip) && address.Equals(Normalize(ip)))
            .Select(entry => entry["DeviceId"])
            .Take(2)
            .ToArray();

        return origin.Length == 1 && !string.IsNullOrWhiteSpace(origin[0]) &&
               entries.Count(entry => entry["DeviceId"] == origin[0]) == 1
            ? origin[0]
            : null;
    }

    public static bool TryReadDeviceClaim(HttpRequest request, out string? claim)
    {
        claim = null;
        foreach (var name in new[] { "device_id", "deviceid" })
        {
            if (!request.Query.TryGetValue(name, out var values))
                continue;

            if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]) ||
                (claim != null && claim != values[0]))
                return false;

            claim = values[0];
        }

        return true;
    }

    private static IPAddress? Normalize(IPAddress? address) =>
        address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address;
}
