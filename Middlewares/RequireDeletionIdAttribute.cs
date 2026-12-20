using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Primitives;

namespace Integracao.ControlID.PoC.Middlewares;

[AttributeUsage(AttributeTargets.Method)]
public sealed class RequireDeletionIdAttribute : ActionFilterAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        // O vínculo MVC pode escolher o primeiro valor ou usar zero na ausência do parâmetro.
        if (!context.ModelState.IsValid || !context.ActionArguments.TryGetValue("id", out var argument))
        {
            context.Result = new BadRequestResult();
            return;
        }

        var id = (long)argument!;
        var request = context.HttpContext.Request;
        if ((request.RouteValues.TryGetValue("id", out var route) && !Matches(Convert.ToString(route, CultureInfo.InvariantCulture), id)) ||
            request.Query.Keys.Any(IsIdArray) ||
            (request.Query.TryGetValue("id", out var query) && !Matches(query, id)) ||
            (request.HasFormContentType && (request.Form.Keys.Any(IsIdArray) ||
                (request.Form.TryGetValue("id", out var form) && !Matches(form, id)))))
            context.Result = new BadRequestResult();
    }

    private static bool IsIdArray(string key) => key.StartsWith("id[", StringComparison.OrdinalIgnoreCase);

    private static bool Matches(StringValues values, long id) =>
        values.Count == 1 && long.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed == id;
}
