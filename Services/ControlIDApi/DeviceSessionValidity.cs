using System.Text.Json;

namespace Integracao.ControlID.PoC.Services.ControlIDApi;

internal static class DeviceSessionValidity
{
    internal static bool TryRead(JsonElement element, out bool value, params string[] propertyNames)
    {
        // Uma resposta de erro não confirma nem invalida a sessão já vinculada.
        if (element.ValueKind != JsonValueKind.Object || element.TryGetProperty("error", out _))
        {
            value = false;
            return false;
        }

        foreach (var propertyName in propertyNames)
        {
            JsonElement property = default;
            foreach (var field in element.EnumerateObject())
            {
                if (!field.NameEquals(propertyName))
                    continue;
                if (property.ValueKind != JsonValueKind.Undefined)
                {
                    value = false;
                    return false;
                }
                property = field.Value;
            }
            if (property.ValueKind == JsonValueKind.Undefined)
                continue;

            switch (property.ValueKind)
            {
                case JsonValueKind.True:
                case JsonValueKind.False:
                    value = property.GetBoolean();
                    return true;
                case JsonValueKind.String:
                    if (bool.TryParse(property.GetString(), out value))
                        return true;

                    if (property.GetString() == "1")
                    {
                        value = true;
                        return true;
                    }

                    if (property.GetString() == "0")
                    {
                        value = false;
                        return true;
                    }
                    break;
                case JsonValueKind.Number:
                    if (property.TryGetInt32(out var numericValue) && numericValue is 0 or 1)
                    {
                        value = numericValue == 1;
                        return true;
                    }
                    break;
            }

            // Um campo prioritário malformado não pode ser substituído por um alias positivo.
            value = false;
            return false;
        }

        value = false;
        return false;
    }
}
