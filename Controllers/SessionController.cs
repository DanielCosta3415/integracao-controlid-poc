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

                if (result.StatusCode != 200 || document == null ||
                    !DeviceSessionValidity.TryRead(document.RootElement, out var isValid, "session_is_valid", "sessionIsValid", "valid"))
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
                TempData["StatusMessage"] = "Erro ao validar sessão. Confira o estado da conexão antes de tentar novamente.";
                TempData["StatusType"] = "danger";
                _logger.LogError("Erro ao validar sessão no dispositivo {DeviceRef}: {FailureType}",
                    PrivacyLogHelper.PseudonymizeEndpoint(deviceAddress), ex.GetType().Name);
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
            Services.Security.DeviceFormContext.Renew(HttpContext.Session);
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
    }
}




