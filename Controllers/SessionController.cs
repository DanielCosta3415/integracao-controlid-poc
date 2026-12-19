using System;
using System.Text.Json;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.ViewModels.Session;
using Microsoft.AspNetCore.Http;
using Integracao.ControlID.PoC.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Integracao.ControlID.PoC.Controllers
{
    [Authorize(Roles = AppSecurityRoles.Administrator)]
    public class SessionController : Controller
    {
        private readonly OfficialControlIdApiService _officialApi;
        private readonly ILogger<SessionController> _logger;
        private const string SessionDeviceAddressKey = "ControlID_DeviceAddress";
        private const string SessionConnectionOriginKey = "ControlID_ConnectionOrigin";

        public SessionController(OfficialControlIdApiService officialApi, ILogger<SessionController> logger)
        {
            _officialApi = officialApi;
            _logger = logger;
        }

        // GET: /Session/Status
        public IActionResult Status()
        {
            _officialApi.TryGetConnection(out string deviceAddress, out string sessionString);

            var model = new SessionStatusViewModel
            {
                DeviceAddress = deviceAddress,
                SessionString = sessionString,
                SessionValid = null,
                StatusMessage = TempData["StatusMessage"] as string,
                StatusType = TempData["StatusType"] as string
            };
            return View(model);
        }

        // POST: /Session/Validate
        [Middlewares.DeviceSessionWrite]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Validate()
        {
            if (!_officialApi.TryGetConnection(out string deviceAddress, out _))
            {
                TempData["StatusMessage"] = "Não há uma sessão ativa para validar.";
                TempData["StatusType"] = "warning";
                return RedirectToAction(nameof(Status));
            }

            try
            {
                var (result, document) = await _officialApi.InvokeJsonAsync("session-is-valid");

                if (!result.Success)
                {
                    TempData["StatusMessage"] = BuildErrorMessage("Falha ao validar a sessão", result);
                    TempData["StatusType"] = "danger";
                    _logger.LogWarning(
                        "Falha ao validar sessão no dispositivo {DeviceRef}, status: {StatusCode}",
                        PrivacyLogHelper.PseudonymizeEndpoint(deviceAddress),
                        result.StatusCode);
                    return RedirectToAction(nameof(Status));
                }

                if (document == null || !TryGetBoolean(document.RootElement, out var isValid, "session_is_valid", "sessionIsValid", "valid"))
                {
                    TempData["StatusMessage"] = "Não foi possível confirmar a validade da sessão. Verifique a resposta do equipamento e tente novamente.";
                    TempData["StatusType"] = "danger";
                }
                else if (isValid)
                {
                    TempData["StatusMessage"] = "Sessão válida!";
                    TempData["StatusType"] = "success";
                }
                else
                {
                    _officialApi.ClearDeviceSession();
                    TempData["StatusMessage"] = "Sessão inválida ou expirada.";
                    TempData["StatusType"] = "danger";
                }
            }
            catch (Exception ex)
            {
                TempData["StatusMessage"] = SecurityTextHelper.BuildSafeUserMessage("Erro ao validar sessão", ex);
                TempData["StatusType"] = "danger";
                _logger.LogError(ex, "Erro ao validar sessão no dispositivo {DeviceRef}", PrivacyLogHelper.PseudonymizeEndpoint(deviceAddress));
            }

            return RedirectToAction(nameof(Status));
        }

        // POST: /Session/Clear
        [Middlewares.DeviceSessionWrite]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Clear()
        {
            var hadSession = _officialApi.TryGetConnection(out _, out _);
            _officialApi.ClearDeviceSession();
            HttpContext.Session.Remove(SessionDeviceAddressKey);
            HttpContext.Session.Remove(SessionConnectionOriginKey);
            HttpContext.Session.Remove("ControlID_DeviceName");
            HttpContext.Session.Remove("ControlID_DeviceSerial");
            HttpContext.Session.Remove("ControlID_DeviceFirmware");

            TempData["StatusMessage"] = hadSession
                ? "Conexão com o equipamento removida da PoC. Sua conta local continua conectada."
                : "Não havia sessão ativa do equipamento. O contexto de conexão foi limpo.";
            TempData["StatusType"] = hadSession ? "success" : "warning";

            return RedirectToAction(nameof(Status));
        }

        private static string BuildErrorMessage(string prefix, OfficialApiInvocationResult result)
        {
            return SecurityTextHelper.BuildApiFailureMessage(result, prefix);
        }

        private static bool TryGetBoolean(JsonElement element, out bool value, params string[] propertyNames)
        {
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
}




