using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Integracao.ControlID.PoC.Services.Security;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class SingleSubmissionAttribute : ActionFilterAttribute
{
    private const int Capacity = 16;

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var http = context.HttpContext;
        if (http.Items[typeof(SingleSubmissionAttribute)] is not string reference)
        {
            context.Result = new BadRequestResult();
            return;
        }

        // A fila de sessão serializa o teste e a reserva. Mesmo uma resposta perdida
        // pode corresponder a um comando executado pelo equipamento.
        var key = $"ControlID_Submissions:{context.ActionDescriptor.Id}";
        var recent = http.Session.GetString(key) ?? string.Empty;
        if (recent.Contains(reference + ";", StringComparison.Ordinal))
        {
            http.Response.Headers.CacheControl = "no-store";
            context.Result = new ConflictObjectResult("Formulário já enviado. Confira o resultado no equipamento antes de iniciar outra operação.");
            return;
        }

        var updated = reference + ";" + recent;
        http.Session.SetString(key, updated[..Math.Min(updated.Length, Capacity * (reference.Length + 1))]);
    }
}
