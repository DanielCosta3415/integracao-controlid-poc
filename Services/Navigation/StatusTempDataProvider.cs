using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace Integracao.ControlID.PoC.Services.Navigation;

internal sealed class StatusTempDataProvider(ITempDataProvider cookies, ILogger<StatusTempDataProvider> logger)
    : ITempDataProvider
{
    public IDictionary<string, object?> LoadTempData(HttpContext context) => cookies.LoadTempData(context);

    public void SaveTempData(HttpContext context, IDictionary<string, object?> values)
    {
        try
        {
            cookies.SaveTempData(context, values);
        }
        catch (Exception ex) when (IsStorageFailure(ex) && values.Count > 0 &&
            values.Keys.All(key => key is "StatusMessage" or "StatusType"))
        {
            // MVC grava após a ação. Uma falha no aviso não deve induzir a repetição da operação.
            logger.LogWarning("Falha ao gravar aviso temporário: {FailureType}", ex.GetType().Name);
            if (context.Response.HasStarted)
                return;

            try
            {
                // Não deixe um aviso anterior ser interpretado como resultado da operação atual.
                cookies.SaveTempData(context, new Dictionary<string, object?>());
            }
            catch (Exception cleanup) when (IsStorageFailure(cleanup))
            {
                logger.LogWarning("Falha ao limpar aviso temporário: {FailureType}", cleanup.GetType().Name);
            }
        }
    }

    private static bool IsStorageFailure(Exception error) =>
        error is IOException or CryptographicException or InvalidOperationException;
}
