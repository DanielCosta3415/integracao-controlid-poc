using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Primitives;

namespace Integracao.ControlID.PoC.Middlewares;

[AttributeUsage(AttributeTargets.Method)]
public sealed class RequireDeletionIdAttribute : RequireDeviceRecordIdAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!context.ModelState.IsValid)
        {
            context.Result = new BadRequestResult();
            return;
        }
        base.OnActionExecuting(context);
    }
}

[AttributeUsage(AttributeTargets.Method)]
public class RequireDeviceRecordIdAttribute : ActionFilterAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        // O vínculo MVC pode escolher o primeiro valor ou usar zero na ausência do parâmetro.
        if (context.ModelState.GetFieldValidationState("id") == Microsoft.AspNetCore.Mvc.ModelBinding.ModelValidationState.Invalid ||
            !context.ActionArguments.TryGetValue("id", out var argument))
        {
            context.Result = new BadRequestResult();
            return;
        }

        var id = (long)argument!;
        var request = context.HttpContext.Request;
        if ((request.RouteValues.TryGetValue("id", out var route) && !Matches(Convert.ToString(route, CultureInfo.InvariantCulture), id)) ||
            !Consistent(request.Query, id) ||
            (request.HasFormContentType && !Consistent(request.Form, id)))
            context.Result = new BadRequestResult();
    }

    private static bool Consistent(IEnumerable<KeyValuePair<string, StringValues>> fields, long id)
    {
        foreach (var (key, values) in fields)
        {
            if (key.StartsWith("id[", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("model[id]", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("model.id[", StringComparison.OrdinalIgnoreCase))
                return false;
            if ((key.Equals("id", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("model.id", StringComparison.OrdinalIgnoreCase)) && !Matches(values, id))
                return false;
        }

        return true;
    }

    private static bool Matches(StringValues values, long id) =>
        values.Count == 1 && long.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed == id;
}
