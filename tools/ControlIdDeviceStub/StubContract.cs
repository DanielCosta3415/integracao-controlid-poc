using System.Text.Json.Nodes;

internal static class StubContract
{
    // Bounded fixture contract, based on the local catalog, not a firmware allowlist.
    private static readonly IReadOnlyDictionary<string, (string Method, bool Json)> Routes =
        new Dictionary<string, (string, bool)>(StringComparer.Ordinal)
        {
            ["/login.fcgi"] = ("POST", true),
            ["/logout.fcgi"] = ("POST", false),
            ["/session_is_valid.fcgi"] = ("POST", false),
            ["/system_information.fcgi"] = ("POST", false),
            ["/load_objects.fcgi"] = ("POST", true),
            ["/create_objects.fcgi"] = ("POST", true),
            ["/export_objects.fcgi"] = ("POST", true),
            ["/door_state.fcgi"] = ("POST", true),
            ["/get_catra_info.fcgi"] = ("GET", false),
            ["/gpio_state.fcgi"] = ("POST", true)
        };

    // Keep permissive routes observable without accepting user-provided metric labels.
    private static readonly HashSet<string> MetricRoutes = new(StringComparer.Ordinal)
    {
        "/alarm_status.fcgi",
        "/buzzer_buzz.fcgi",
        "/cancel_remote_enroll.fcgi",
        "/change_idcloud_code.fcgi",
        "/change_login.fcgi",
        "/connection_test.fcgi",
        "/create_objects.fcgi",
        "/create_or_modify_objects.fcgi",
        "/delete_admins.fcgi",
        "/destroy_objects.fcgi",
        "/door_state.fcgi",
        "/execute_actions.fcgi",
        "/export_afd.fcgi",
        "/export_audit_logs.fcgi",
        "/export_objects.fcgi",
        "/finalize_sip_call.fcgi",
        "/get_audio_access_message.fcgi",
        "/get_catra_info.fcgi",
        "/get_configuration.fcgi",
        "/get_pjsip_audio_message.fcgi",
        "/get_sip_status.fcgi",
        "/get_vpn_file.fcgi",
        "/get_vpn_information.fcgi",
        "/get_vpn_status.fcgi",
        "/gpio_state.fcgi",
        "/has_audio_access_messages.fcgi",
        "/has_pjsip_audio_message.fcgi",
        "/has_vpn_file.fcgi",
        "/idflex_upgrade_enterprise.fcgi",
        "/is_valid_biometry.fcgi",
        "/load_objects.fcgi",
        "/login.fcgi",
        "/logo.fcgi",
        "/logo_change.fcgi",
        "/logo_destroy.fcgi",
        "/logout.fcgi",
        "/make_sip_call.fcgi",
        "/message_to_screen.fcgi",
        "/modify_objects.fcgi",
        "/nslookup_test.fcgi",
        "/ping_test.fcgi",
        "/reboot.fcgi",
        "/reboot_recovery.fcgi",
        "/remote_enroll.fcgi",
        "/remote_led_control.fcgi",
        "/remote_user_authorization.fcgi",
        "/remove_custom_video.fcgi",
        "/report_generate.fcgi",
        "/reread_leds_settings.fcgi",
        "/reset_to_factory_default.fcgi",
        "/save_screenshot.fcgi",
        "/send_video.fcgi",
        "/session_is_valid.fcgi",
        "/set_audio_access_message.fcgi",
        "/set_configuration.fcgi",
        "/set_custom_video.fcgi",
        "/set_network_interlock.fcgi",
        "/set_pjsip_audio_message.fcgi",
        "/set_system_network.fcgi",
        "/set_system_time.fcgi",
        "/set_vpn_file.fcgi",
        "/set_vpn_information.fcgi",
        "/ssl_certificate_change.fcgi",
        "/system_information.fcgi",
        "/upgrade_ten_thousand_face_templates.fcgi",
        "/user_destroy_image.fcgi",
        "/user_get_image.fcgi",
        "/user_get_image_list.fcgi",
        "/user_hash_password.fcgi",
        "/user_list_images",
        "/user_list_images.fcgi",
        "/user_set_image.fcgi",
        "/user_set_image_list.fcgi",
        "/user_test_image.fcgi",
    };

    internal static string MetricLabel(string path) => MetricRoutes.Contains(path) ? path : "/other";

    public static IResult? CheckRoute(HttpRequest request, string path)
    {
        if (!Routes.TryGetValue(path, out var contract))
            return Error(404, "unknown_route", "Rota fora do contrato sintetico estrito.");

        if (!string.Equals(request.Method, contract.Method, StringComparison.Ordinal))
        {
            request.HttpContext.Response.Headers.Allow = contract.Method;
            return Error(405, "invalid_method", "Metodo fora do contrato sintetico.");
        }

        return null;
    }

    public static IResult? CheckBody(HttpRequest request, string path, JsonNode? body)
    {
        if (!Routes[path].Json)
            return body == null ? null : Error(400, "unexpected_body", "A rota nao aceita corpo.");
        if (body == null)
            return Error(400, "missing_body", "Esperado um objeto JSON.");
        if (!request.HasJsonContentType())
            return Error(415, "invalid_media_type", "Esperado Content-Type JSON.");

        var valid = path switch
        {
            "/login.fcgi" => IsText(body["login"]) && IsText(body["password"]),
            "/load_objects.fcgi" => IsText(body["object"]) &&
                (body["fields"] == null || body["fields"] is JsonArray fields && fields.All(IsText)) &&
                (body["order"] == null || body["order"] is JsonArray order && StubObjectQuery.IsValidOrder(order)) &&
                (body["where"] == null || body["where"] is JsonObject where &&
                    where.All(static item => item.Value is JsonObject)) &&
                (body["offset"] == null || IsInteger(body["offset"], 0, 1_000_000)) &&
                (body["limit"] == null || IsInteger(body["limit"], 1, 10_000)),
            "/create_objects.fcgi" => IsObjectBatch(body, allowSingle: false),
            "/export_objects.fcgi" => IsText(body["object"]),
            "/gpio_state.fcgi" => IsInteger(body["gpio"], 1, int.MaxValue),
            _ => true
        };

        return valid ? null : Error(400, "invalid_body", "Campos ausentes ou invalidos para a fixture.");
    }

    public static IResult Error(int status, string code, string message) =>
        Results.Json(new { code, error = message }, statusCode: status);

    internal static bool IsObjectBatch(JsonNode? body, bool allowSingle) =>
        body is JsonObject request && IsText(request["object"]) &&
        (allowSingle && request["values"] is JsonObject ||
         request["values"] is JsonArray { Count: > 0 } rows && rows.All(static row => row is JsonObject));

    internal static bool IsText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text);

    private static bool IsInteger(JsonNode? node, int min, int max) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) && number >= min && number <= max;
}
