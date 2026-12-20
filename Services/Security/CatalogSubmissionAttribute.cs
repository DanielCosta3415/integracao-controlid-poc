using Integracao.ControlID.PoC.ViewModels.OfficialApi;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Integracao.ControlID.PoC.Services.Security;

internal sealed class CatalogSubmissionAttribute : SingleSubmissionAttribute
{
    // O catálogo também usa POST para consultas. Novas operações exigem revisão
    // antes de permitir a repetição do mesmo formulário.
    private static readonly HashSet<string> Repeatable = new(StringComparer.OrdinalIgnoreCase)
    {
        "session-is-valid", "load-objects", "export-objects", "get-configuration",
        "door-state", "get-catra-info", "user-get-image", "user-list-images",
        "user-get-image-list", "logo-get", "system-information", "get-vpn-information",
        "get-vpn-status", "has-vpn-file", "alarm-status", "get-pjsip-audio-message",
        "has-pjsip-audio-message", "get-sip-status", "get-audio-access-message",
        "has-audio-access-messages"
    };

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var model = context.ActionArguments.Values.OfType<OfficialApiInvokeViewModel>().SingleOrDefault();
        if (!Repeatable.Contains(model?.EndpointId ?? string.Empty))
            base.OnActionExecuting(context);
    }
}
