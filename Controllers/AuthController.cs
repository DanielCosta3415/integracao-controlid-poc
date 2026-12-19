using System;
using System.Security.Claims;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Models.Security;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Observability;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.ViewModels.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Integracao.ControlID.PoC.Controllers
{
    public class AuthController : Controller
    {
        private readonly OfficialControlIdApiService _officialApi;
        private readonly UserRepository _userRepository;
        private readonly ILogger<AuthController> _logger;
        private readonly IWebHostEnvironment _environment;
        private const string SessionDeviceAddressKey = "ControlID_DeviceAddress";

        public AuthController(OfficialControlIdApiService officialApi, UserRepository userRepository, ILogger<AuthController> logger, IWebHostEnvironment environment)
        {
            _officialApi = officialApi;
            _userRepository = userRepository;
            _logger = logger;
            _environment = environment;
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult LocalLogin(string? returnUrl = null)
        {
            if (User.Identity?.IsAuthenticated == true)
                return RedirectToLocal(returnUrl);

            ViewData["ReturnUrl"] = NormalizeLocalReturnUrl(returnUrl);
            return View(new LoginViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [AllowAnonymous]
        [EnableRateLimiting("LocalAuth")]
        public async Task<IActionResult> LocalLogin(LoginViewModel model, string? returnUrl = null)
        {
            ViewData["ReturnUrl"] = NormalizeLocalReturnUrl(returnUrl);

            if (!ModelState.IsValid)
                return View(model);

            var user = await _userRepository.GetUserByUsernameOrEmailAsync(model.Username);
            if (user == null ||
                !string.Equals(user.Status, "active", StringComparison.OrdinalIgnoreCase) ||
                !CryptoHelper.VerifyPassword(model.Password, user.PasswordHash, user.Salt) ||
                (!CryptoHelper.IsPbkdf2Hash(user.PasswordHash) &&
                 !await _userRepository.TryUpdatePasswordAsync(user, CryptoHelper.HashPassword(model.Password), HttpContext.RequestAborted)))
            {
                ModelState.AddModelError(string.Empty, "Usuário local, e-mail ou senha inválidos.");
                OperationalMetrics.RecordLocalAuth("failed");
                _logger.LogWarning(
                    OperationalEventIds.LocalAuthFailed,
                    "Falha de login local para identificador {IdentifierRef}.",
                    PrivacyLogHelper.PseudonymizeUser(model.Username));
                return View(model);
            }

            var role = AppSecurityRoles.Normalize(user.Role);
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new(ClaimTypes.Name, user.Username),
                new(ClaimTypes.Role, role),
                new(ClaimTypes.Email, user.Email)
            };

            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            var principal = new ClaimsPrincipal(identity);
            var authProperties = new AuthenticationProperties
            {
                IsPersistent = model.RememberMe,
                AllowRefresh = true,
                IssuedUtc = TimeProvider.System.GetUtcNow()
            };
            LocalAuthTicket.Bind(authProperties, user);

            await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, authProperties);

            OperationalMetrics.RecordLocalAuth("succeeded", role);
            _logger.LogInformation(
                OperationalEventIds.LocalAuthSucceeded,
                "Login local realizado para {UserRef} com papel {Role}.",
                BuildUserRef(user),
                role);
            return RedirectToLocal(returnUrl);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Middlewares.DeviceSessionWrite]
        public async Task<IActionResult> LocalLogout()
        {
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            HttpContext.Session.Clear();
            TempData["StatusMessage"] = "Sessão local encerrada com sucesso.";
            TempData["StatusType"] = "success";
            _logger.LogInformation(OperationalEventIds.LocalLogoutSucceeded, "Logout local realizado para a sessao atual.");
            return RedirectToAction(nameof(LocalLogin));
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult AccessDenied()
        {
            return View();
        }

        [HttpGet]
        public IActionResult Login()
        {
            return View(new LoginViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Middlewares.DeviceSessionWrite]
        public async Task<IActionResult> Login(LoginViewModel model)
        {
            if (!ModelState.IsValid)
                return View(model);

            var deviceAddress = HttpContext.Session.GetString(SessionDeviceAddressKey);
            if (string.IsNullOrWhiteSpace(deviceAddress))
            {
                ModelState.AddModelError(string.Empty, "Nenhum dispositivo conectado. Conecte-se a um equipamento Control iD primeiro.");
                return View(model);
            }

            try
            {
                // Carregue o provedor antes de abrir uma sessão que não poderemos anunciar.
                TempData.Load();
                var (result, document) = await _officialApi.InvokeJsonDirectAsync(
                    "login",
                    deviceAddress,
                    payload: new { login = model.Username, password = model.Password });

                if (!result.Success)
                {
                    ModelState.AddModelError(string.Empty, BuildErrorMessage("Falha ao autenticar no dispositivo", result));
                    OperationalMetrics.RecordLocalAuth("device_failed");
                    _logger.LogWarning(
                        OperationalEventIds.DeviceAuthFailed,
                        "Falha de login no dispositivo Control iD {DeviceRef}. Status: {StatusCode}",
                        PrivacyLogHelper.PseudonymizeEndpoint(deviceAddress),
                        result.StatusCode);
                    return View(model);
                }

                if (result.StatusCode != 200 || document == null || !TryGetSessionToken(document.RootElement, out var sessionString))
                {
                    ModelState.AddModelError(string.Empty, "A resposta do dispositivo não continha uma sessão válida.");
                    OperationalMetrics.RecordLocalAuth("device_unexpected_response");
                    _logger.LogWarning(
                        OperationalEventIds.DeviceAuthFailed,
                        "Resposta inesperada no login do dispositivo {DeviceRef}. Status: {StatusCode}. ResponseLength: {ResponseLength} bytes.",
                        PrivacyLogHelper.PseudonymizeEndpoint(deviceAddress),
                        result.StatusCode,
                        result.ResponseBodyLength);
                    return View(model);
                }

                _officialApi.SetDeviceSession(deviceAddress, sessionString);

                TempData["StatusMessage"] = "Login realizado com sucesso!";
                TempData["StatusType"] = "success";
                OperationalMetrics.RecordLocalAuth("device_succeeded");
                _logger.LogInformation(
                    OperationalEventIds.DeviceAuthSucceeded,
                    "Login realizado no dispositivo {DeviceRef} para o usuário {UserRef}",
                    PrivacyLogHelper.PseudonymizeEndpoint(deviceAddress),
                    PrivacyLogHelper.PseudonymizeUser(model.Username));

                return RedirectToAction("Index", "Home");
            }
            catch (Exception ex)
            {
                ModelState.AddModelError(string.Empty, DeviceAuthError("Erro ao autenticar", ex));
                OperationalMetrics.RecordLocalAuth("device_error");
                _logger.LogError(
                    OperationalEventIds.DeviceAuthFailed,
                    "Erro ao fazer login no dispositivo Control iD em {DeviceRef}: {FailureType}",
                    PrivacyLogHelper.PseudonymizeEndpoint(deviceAddress), ex.GetType().Name);
                return View(model);
            }
        }

        [HttpGet]
        [Middlewares.DeviceSessionWrite]
        public async Task<IActionResult> Logout()
        {
            // SECURITY: mantém compatibilidade com o endpoint GET existente, mas
            // bloqueia navegação cross-site para reduzir risco de CSRF em logout.
            if (!IsSameOriginNavigation(Request))
            {
                TempData["StatusMessage"] = "Confirme o logout a partir da própria interface da PoC para proteger a sessão ativa.";
                TempData["StatusType"] = "warning";
                return RedirectToAction(nameof(Status));
            }

            return await LogoutCoreAsync();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [ActionName("Logout")]
        [Middlewares.DeviceSessionWrite]
        public async Task<IActionResult> LogoutPost()
        {
            return await LogoutCoreAsync();
        }

        private async Task<IActionResult> LogoutCoreAsync()
        {
            if (!_officialApi.TryGetConnection(out var deviceAddress, out _))
            {
                TempData["StatusMessage"] = "Nenhuma sessão de login ativa.";
                TempData["StatusType"] = "warning";
                return RedirectToAction("Index", "Home");
            }

            try
            {
                var result = await _officialApi.InvokeAsync("logout");

                if (IsLogoutAccepted(result))
                {
                    TempData["StatusMessage"] = "Resposta de logout aceita. A sessão do equipamento foi removida da PoC.";
                    TempData["StatusType"] = "success";
                    _logger.LogInformation("Resposta de logout aceita para o dispositivo {DeviceRef}", PrivacyLogHelper.PseudonymizeEndpoint(deviceAddress));
                }
                else
                {
                    TempData["StatusMessage"] = LogoutUnconfirmed;
                    TempData["StatusType"] = "danger";
                    _logger.LogWarning(
                        "Falha ao realizar logout no dispositivo {DeviceRef}, status: {StatusCode}",
                        PrivacyLogHelper.PseudonymizeEndpoint(deviceAddress),
                        result.StatusCode);
                }
            }
            catch (Exception ex)
            {
                TempData["StatusMessage"] = LogoutUnconfirmed;
                TempData["StatusType"] = "danger";
                _logger.LogError("Erro ao realizar logout do dispositivo Control iD em {DeviceRef}: {FailureType}",
                    PrivacyLogHelper.PseudonymizeEndpoint(deviceAddress), ex.GetType().Name);
            }
            finally
            {
                _officialApi.ClearDeviceSession();
            }
            return RedirectToAction("Index", "Home");
        }

        private const string LogoutUnconfirmed =
            "Encerramento remoto não confirmado. A sessão do equipamento foi removida da PoC. Verifique o encerramento no equipamento.";

        private static bool IsLogoutAccepted(OfficialApiInvocationResult result)
        {
            if (!result.Success || result.StatusCode is not (200 or 204))
                return false;
            if (result.ResponseBodyLength == 0)
                return true;
            if (result.ResponseBodyIsBase64)
                return false;

            // O contrato não prevê dados; o simulador também admite um objeto vazio.
            using var document = JsonDocument.Parse(result.ResponseBody);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                !document.RootElement.EnumerateObject().Any();
        }

        [HttpGet]
        public IActionResult Status()
        {
            var sessionString = _officialApi.GetSessionString();
            var deviceAddress = HttpContext.Session.GetString(SessionDeviceAddressKey);
            var viewModel = new AuthStatusViewModel
            {
                DeviceAddress = deviceAddress,
                SessionString = sessionString,
                IsAuthenticated = !string.IsNullOrWhiteSpace(sessionString)
            };
            return View(viewModel);
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> Register()
        {
            if (!await CanRegisterLocalUserAsync())
                return Forbid();

            return View(new RegisterViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [AllowAnonymous]
        [EnableRateLimiting("LocalAuth")]
        public async Task<IActionResult> Register(RegisterViewModel model, CancellationToken cancellationToken = default)
        {
            if (!await CanRegisterLocalUserAsync())
                return Forbid();

            if (!ModelState.IsValid)
                return View(model);

            var allowAdditionalUsers = User.Identity?.IsAuthenticated == true &&
                                       User.IsInRole(AppSecurityRoles.Administrator);
            var registration = await _userRepository.RegisterLocalUserAsync(
                new UserLocal
                {
                    Name = model.Name,
                    Registration = model.Username,
                    Username = model.Username,
                    Email = model.Email,
                    Phone = model.Phone ?? string.Empty,
                    PasswordHash = CryptoHelper.HashPassword(model.Password),
                    Salt = string.Empty,
                    Status = "active"
                },
                allowAdditionalUsers,
                allowBootstrapAdministrator: _environment.IsDevelopment(),
                cancellationToken: cancellationToken);

            if (registration.Status == LocalUserRegistrationStatus.RegistrationClosed)
                return Forbid();

            if (registration.Status == LocalUserRegistrationStatus.DuplicateUsername)
            {
                ModelState.AddModelError(nameof(model.Username), "Já existe um usuário local com esse identificador.");
                return View(model);
            }

            if (registration.Status == LocalUserRegistrationStatus.DuplicateEmail)
            {
                ModelState.AddModelError(nameof(model.Email), "Já existe um usuário local com esse e-mail.");
                return View(model);
            }

            if (registration.Status == LocalUserRegistrationStatus.DuplicateIdentity)
            {
                ModelState.AddModelError(string.Empty, "Já existe um usuário local com esse usuário ou e-mail.");
                return View(model);
            }

            var user = registration.User!;
            var isBootstrapAdmin = registration.IsBootstrapAdministrator;

            TempData["StatusMessage"] = isBootstrapAdmin
                ? "Administrador local registrado com sucesso. Faça login local para operar a PoC."
                : "Usuário local registrado com sucesso.";
            TempData["StatusType"] = "success";
            _logger.LogInformation(
                "Usuário local {UserRef} registrado com papel {Role}.",
                PrivacyLogHelper.SanitizeForLog(BuildUserRef(user)),
                PrivacyLogHelper.SanitizeForLog(user.Role));

            return RedirectToAction(nameof(LocalLogin));
        }

        [HttpGet]
        public IActionResult ChangePassword()
        {
            return View(new ChangePasswordViewModel
            {
                Username = User.Identity?.Name ?? string.Empty
            });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model)
        {
            if (!ModelState.IsValid)
                return View(model);

            if (!long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), NumberStyles.None, CultureInfo.InvariantCulture, out var callerId))
                return Forbid();

            var user = await _userRepository.GetUserByIdAsync(callerId);
            if (user is null)
                return Forbid();

            if (user.NormalizedUsername != LocalIdentityPolicy.NormalizeIdentifier(model.Username))
            {
                if (!User.IsInRole(AppSecurityRoles.Administrator))
                    return Forbid();

                user = await _userRepository.GetUserByUsernameOrEmailAsync(model.Username);
            }

            if (user == null)
            {
                ModelState.AddModelError(nameof(model.Username), "Usuário local não encontrado.");
                return View(model);
            }

            if (!CryptoHelper.VerifyPassword(model.CurrentPassword, user.PasswordHash, user.Salt))
            {
                ModelState.AddModelError(nameof(model.CurrentPassword), "A senha atual informada é inválida.");
                return View(model);
            }

            var updated = await _userRepository.TryUpdatePasswordAsync(
                user, CryptoHelper.HashPassword(model.NewPassword), HttpContext.RequestAborted);
            if (!updated)
            {
                ModelState.AddModelError(string.Empty, "Não foi possível atualizar a senha local no banco da PoC.");
                return View(model);
            }

            TempData["StatusMessage"] = "Senha local alterada com sucesso.";
            TempData["StatusType"] = "success";
            _logger.LogInformation("Senha local atualizada para o usuário {UserRef}.", BuildUserRef(user));

            return RedirectToAction(nameof(Status));
        }

        private static string DeviceAuthError(string context, Exception failure) =>
            failure is InvalidOperationException
                ? $"{context}: verifique a conexão e a sessão do equipamento."
                : SecurityTextHelper.BuildSafeUserMessage(context, failure);

        private static string BuildErrorMessage(string prefix, OfficialApiInvocationResult result)
        {
            return SecurityTextHelper.BuildApiFailureMessage(result, prefix);
        }

        private static string BuildUserRef(UserLocal user)
        {
            return PrivacyLogHelper.PseudonymizeUser(user.Id > 0
                ? user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : user.Username);
        }

        private async Task<bool> CanRegisterLocalUserAsync()
        {
            if (_environment.IsDevelopment() && await _userRepository.CountUsersAsync() == 0)
                return true;

            return User.Identity?.IsAuthenticated == true &&
                   User.IsInRole(AppSecurityRoles.Administrator);
        }

        private IActionResult RedirectToLocal(string? returnUrl)
        {
            var normalizedReturnUrl = NormalizeLocalReturnUrl(returnUrl);
            return LocalRedirect(normalizedReturnUrl);
        }

        private string NormalizeLocalReturnUrl(string? returnUrl)
        {
            return Url.IsLocalUrl(returnUrl) ? returnUrl! : Url.Action("Index", "Home") ?? "/";
        }

        private static bool IsSameOriginNavigation(HttpRequest request)
        {
            var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
            if (string.Equals(fetchSite, "cross-site", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        private static bool TryGetSessionToken(JsonElement element, out string value)
        {
            value = string.Empty;
            if (element.ValueKind != JsonValueKind.Object)
                return false;

            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("error"))
                    return false;
                if (!property.NameEquals("session"))
                    continue;
                if (value.Length != 0 || property.Value.ValueKind != JsonValueKind.String)
                    return false;
                value = property.Value.GetString()!;
                if (string.IsNullOrWhiteSpace(value))
                    return false;
            }
            return value.Length != 0;
        }
    }
}
