using System.Text.Json;
using Integracao.ControlID.PoC.Models.ControlIDApi;

namespace Integracao.ControlID.PoC.Services.OperationModes;

internal static class OperationModeResponseReader
{
    internal static long? ReadFirstId(OfficialApiJsonPayload? document)
    {
        if (document?.RootElement.ValueKind != JsonValueKind.Object ||
            document.RootElement.TryGetProperty("error", out _) ||
            !document.RootElement.TryGetProperty("ids", out var ids) ||
            ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() != 1)
        {
            return null;
        }

        return PositiveId(ids[0]);
    }

    private static long? PositiveId(JsonElement value) =>
        value.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
        long.TryParse(value.ToString(), out var id) && id > 0 ? id : null;

    internal static (bool Absent, long? Candidate) ReadOnlineServer(
        OfficialApiJsonPayload? document, string name, string address, string? publicKey)
    {
        if (document?.RootElement.ValueKind != JsonValueKind.Object ||
            document.RootElement.TryGetProperty("error", out _) ||
            !document.RootElement.TryGetProperty("devices", out var devices) ||
            devices.ValueKind != JsonValueKind.Array)
        {
            return default;
        }

        if (devices.GetArrayLength() == 0)
            return (true, null);

        // A consulta filtra por endereço. Nunca escolha o primeiro de vários resultados.
        var row = devices[0];
        if (devices.GetArrayLength() != 1 || row.ValueKind != JsonValueKind.Object ||
            !row.TryGetProperty("id", out var id) ||
            !row.TryGetProperty("name", out var remoteName) || remoteName.ValueKind != JsonValueKind.String ||
            remoteName.GetString() != name ||
            !row.TryGetProperty("ip", out var ip) || ip.ValueKind != JsonValueKind.String ||
            ip.GetString() != address)
            return default;

        var hasKey = row.TryGetProperty("public_key", out var key);
        if (hasKey && key.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            return default;

        var remoteKey = hasKey ? key.GetString() : null;
        return (remoteKey ?? "") == (publicKey ?? "") ? (false, PositiveId(id)) : default;
    }

    internal static string GetConfigString(JsonElement root, string section, string field, string fallback = "")
    {
        if (root.TryGetProperty(section, out var sectionElement) &&
            sectionElement.ValueKind == JsonValueKind.Object &&
            sectionElement.TryGetProperty(field, out var fieldElement))
        {
            return fieldElement.ToString() ?? fallback;
        }

        return fallback;
    }
    internal static bool GetConfigBool(JsonElement root, string section, string field, bool fallback = false)
    {
        var value = GetConfigString(root, section, field, fallback ? "1" : "0");
        return value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }
    internal static int GetConfigInt(JsonElement root, string section, string field, int fallback)
    {
        var value = GetConfigString(root, section, field, fallback.ToString());
        return int.TryParse(value, out var parsed) ? parsed : fallback;
    }
    internal static long? GetConfigLong(JsonElement root, string section, string field)
    {
        var value = GetConfigString(root, section, field, string.Empty);
        return long.TryParse(value, out var parsed) ? parsed : null;
    }
    internal static string? GetRootString(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out var value) ? value.ToString() : null;
    }
    internal static bool? ReadSessionValidity(OfficialApiJsonPayload? document)
    {
        return document?.RootElement.ValueKind == JsonValueKind.Object &&
               document.RootElement.TryGetProperty("session_is_valid", out var value)
            ? ParseBoolean(value.ToString()) : null;
    }

    internal static bool? ParseBoolean(string value) => value == "1" ? true : value == "0" ? false :
        bool.TryParse(value, out var parsed) ? parsed : null;
}
