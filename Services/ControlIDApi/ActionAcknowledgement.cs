using System.Text.Json;
using Integracao.ControlID.PoC.Models.ControlIDApi;

namespace Integracao.ControlID.PoC.Services.ControlIDApi;

internal static class ActionAcknowledgement
{
    // O intertravamento informa allowed/denied por ação; os indicadores
    // booleanos do simulador não substituem o resultado de cada item.
    internal static async ValueTask<bool> IsConfirmedAsync(
        OfficialApiInvocationResult result, HttpContent? request, CancellationToken cancellationToken)
    {
        if (result.StatusCode != 200 || result.ResponseBodyIsBase64)
            return false;

        try
        {
            using var document = JsonDocument.Parse(result.ResponseBody,
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (!HasPositiveIndicators(root))
                return false;

            if (!root.TryGetProperty("actions", out var actions))
                return true;

            if (actions.ValueKind != JsonValueKind.Array || actions.GetArrayLength() == 0 || request == null)
                return false;

            // Compare a sequência enviada, não apenas o número de respostas positivas.
            using var sent = JsonDocument.Parse(await request.ReadAsByteArrayAsync(cancellationToken),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (sent.RootElement.ValueKind != JsonValueKind.Object ||
                !sent.RootElement.TryGetProperty("actions", out var expected) ||
                expected.ValueKind != JsonValueKind.Array || expected.GetArrayLength() != actions.GetArrayLength())
                return false;

            foreach (var (item, command) in actions.EnumerateArray().Zip(expected.EnumerateArray()))
            {
                if (!HasPositiveIndicators(item) ||
                    !item.TryGetProperty("status", out var status) ||
                    status.ValueKind != JsonValueKind.String || !status.ValueEquals("allowed") ||
                    !item.TryGetProperty("action", out var name) || name.ValueKind != JsonValueKind.String ||
                    command.ValueKind != JsonValueKind.Object || !command.TryGetProperty("action", out var target) ||
                    target.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(target.GetString()) ||
                    !name.ValueEquals(target.GetString()))
                    return false;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasPositiveIndicators(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && !value.TryGetProperty("error", out _) &&
        (!value.TryGetProperty("success", out var success) || success.ValueKind == JsonValueKind.True) &&
        (!value.TryGetProperty("executed", out var executed) || executed.ValueKind == JsonValueKind.True);
}
