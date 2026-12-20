using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Integracao.ControlID.PoC.Services.Security;

[AttributeUsage(AttributeTargets.Method)]
internal class SingleSubmissionAttribute : ActionFilterAttribute
{
    private const int Capacity = 16;

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var http = context.HttpContext;
        if (http.Items[typeof(SingleSubmissionAttribute)] is not DeviceFormContext.Submission submission)
        {
            context.Result = new BadRequestResult();
            return;
        }

        // A fila de sessão serializa o teste e a reserva. Mesmo uma resposta perdida
        // pode corresponder a um comando executado pelo equipamento.
        var key = $"ControlID_Submissions:{context.ActionDescriptor.Id}";
        var recent = http.Session.GetString(key) ?? string.Empty;
        var minimumKey = key + ":minimum";
        var entry = submission.Reference + ";";
        if (submission.Version < (http.Session.GetInt32(minimumKey) ?? 0) ||
            recent.Contains(entry, StringComparison.Ordinal))
        {
            http.Response.Headers.CacheControl = "no-store";
            context.Result = new ConflictObjectResult("Formulário já enviado ou expirado. Confira o resultado no equipamento antes de iniciar outra operação.");
            return;
        }

        // O token é compartilhado pelos formulários da página. Avance a versão
        // de emissão, mas expire os tokens antigos apenas para a ação que lotou.
        var updated = entry + recent;
        if (updated.Length >= Capacity * entry.Length)
        {
            var next = checked((http.Session.GetInt32(DeviceFormContext.VersionKey) ?? 0) + 1);
            http.Session.SetInt32(DeviceFormContext.VersionKey, next);
            http.Session.SetInt32(minimumKey, next);
            http.Session.Remove(key);
            return;
        }
        http.Session.SetString(key, updated);
    }
}
