using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Integracao.ControlID.PoC.Services.Push;

public sealed class PushIdempotencyKeyResolver
{
    private const int MaxKeyLength = 128;

    public bool TryResolve(HttpRequest request, string endpoint, string? origin, out Guid? eventId)
    {
        eventId = null;
        var hasQuery = request.Query.TryGetValue("idempotency_key", out var query);
        var hasHeader = request.Headers.TryGetValue("Idempotency-Key", out var header);
        if (!hasQuery && !hasHeader)
            return true;

        if (origin == null || (hasQuery && query.Count != 1) || (hasHeader && header.Count != 1) ||
            (hasQuery && hasHeader && query[0] != header[0]))
            return false;

        var key = hasQuery ? query[0] : header[0];
        if (string.IsNullOrWhiteSpace(key) || key.Length > MaxKeyLength || key.Any(char.IsControl))
            return false;

        eventId = CreateDeterministicGuid(JsonSerializer.Serialize(new[] { "push-event-v2", endpoint, origin, key }));
        return true;
    }

    private static Guid CreateDeterministicGuid(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var guidBytes = hash[..16];

        guidBytes[7] = (byte)((guidBytes[7] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);

        return new Guid(guidBytes);
    }
}
