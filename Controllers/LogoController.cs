using System;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.ViewModels.Logo;
using Integracao.ControlID.PoC.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Integracao.ControlID.PoC.Controllers
{
    [Authorize(Roles = AppSecurityRoles.Administrator)]
    public class LogoController : Controller
    {
        private readonly OfficialControlIdApiService _officialApi;
        private readonly UploadedFileBase64Encoder _fileEncoder;
        private readonly ILogger<LogoController> _logger;

        public LogoController(
            OfficialControlIdApiService officialApi,
            UploadedFileBase64Encoder fileEncoder,
            ILogger<LogoController> logger)
        {
            _officialApi = officialApi;
            _fileEncoder = fileEncoder;
            _logger = logger;
        }

        public async Task<IActionResult> Index()
        {
            var model = new LogoListViewModel();

            if (!_officialApi.TryGetConnection(out _, out _))
            {
                model.ErrorMessage = "É necessário conectar-se e autenticar com um equipamento Control iD.";
                return View(model);
            }

            var slots = await Task.WhenAll(Enumerable.Range(1, 8).Select(id => GetLogoBySlotAsync(id)));
            if (slots.All(slot => slot.ReadFailed))
                model.ErrorMessage = "Não foi possível consultar os slots de logo. Verifique a conexão e tente novamente.";
            else
                model.Logos = slots.ToList();

            return View(model);
        }

        public async Task<IActionResult> Details(long? id)
        {
            if (id == null)
                return NotFound();

            var logo = await GetLogoBySlotAsync(id.Value);
            if (!logo.HasImage)
                return NotFound();

            return View(logo);
        }

        public IActionResult Upload()
        {
            return View(new LogoUploadViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Upload(LogoUploadViewModel model)
        {
            if (!ModelState.IsValid)
                return View(model);

            if (!_officialApi.TryGetConnection(out _, out _))
            {
                ModelState.AddModelError(string.Empty, "É necessário conectar-se e autenticar com um equipamento Control iD.");
                return View(model);
            }

            if (model.LogoFile == null || model.LogoFile.Length == 0)
            {
                ModelState.AddModelError(string.Empty, "Selecione um arquivo de logo válido.");
                return View(model);
            }

            const string invalidLogo = "Envie um arquivo PNG válido de até 2 MB.";
            const string unconfirmed = "Envio não confirmado. Confira o slot do logo antes de repetir.";
            var logoValidation = UploadedFileValidation.Png(invalidLogo);
            if (model.LogoFile.Length > 2 * 1024 * 1024)
            {
                ModelState.AddModelError(string.Empty, invalidLogo);
                return View(model);
            }

            string base64Logo;
            try
            {
                base64Logo = await _fileEncoder.EncodeValidatedAsync(
                    model.LogoFile,
                    "Selecione um arquivo PNG de logo para enviar.",
                    2L * 1024 * 1024,
                    logoValidation);
            }
            catch (InvalidOperationException)
            {
                ModelState.AddModelError(string.Empty, invalidLogo);
                return View(model);
            }
            catch (Exception ex)
            {
                ModelState.AddModelError(string.Empty, "Erro de leitura do arquivo selecionado. Tente novamente.");
                _logger.LogError("Erro de leitura do logo ({ExceptionType}).", ex.GetType().Name);
                return View(model);
            }

            try
            {
                var result = await _officialApi.InvokeAsync(
                    "logo-change",
                    base64Logo,
                    $"id={model.Id}");

                if (result.Success)
                {
                    TempData["StatusMessage"] = $"Logo do slot {model.Id} enviado com sucesso!";
                    TempData["StatusType"] = "success";
                    return RedirectToAction(nameof(Index));
                }

                ModelState.AddModelError(string.Empty, unconfirmed);
            }
            catch (Exception ex)
            {
                ModelState.AddModelError(string.Empty, unconfirmed);
                _logger.LogError("Erro ao enviar logo ({ExceptionType}).", ex.GetType().Name);
            }

            return View(model);
        }

        public async Task<IActionResult> Download(long? id)
        {
            if (id == null)
                return NotFound();

            var result = await _officialApi.InvokeToStreamAsync(
                "logo-get",
                Response.Body,
                (metadata, _) => OfficialApiDownloadResponse.ApplyAsync(
                    Response,
                    metadata,
                    $"logo_slot_{id.Value}.{GetFileExtension(metadata.ContentType)}",
                    "image/png"),
                additionalQuery: $"id={id.Value}",
                cancellationToken: HttpContext.RequestAborted);
            if (!result.Success)
                return OfficialApiDownloadResponse.AbortIfStarted(Response) ? new EmptyResult() : NotFound();

            return new EmptyResult();
        }

        public async Task<IActionResult> Delete(long? id)
        {
            if (id == null)
                return NotFound();

            var logo = await GetLogoBySlotAsync(id.Value);
            if (!logo.HasImage)
                return NotFound();

            return View(new LogoDeleteViewModel
            {
                Id = logo.Id,
                FileName = logo.FileName
            });
        }

        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        [Integracao.ControlID.PoC.Middlewares.RequireDeletionId]
        public async Task<IActionResult> DeleteConfirmed(long id)
        {
            if (!_officialApi.TryGetConnection(out _, out _))
            {
                TempData["StatusMessage"] = "É necessário conectar-se e autenticar com um equipamento Control iD.";
                TempData["StatusType"] = "danger";
                return RedirectToAction(nameof(Index));
            }

            try
            {
                var result = await _officialApi.InvokeAsync("logo-destroy", additionalQuery: $"id={id}");

                TempData["StatusMessage"] = result.Success
                    ? $"Logo do slot {id} excluído com sucesso!"
                    : "Exclusão não confirmada. Confira o slot do logo antes de repetir.";
                TempData["StatusType"] = result.Success ? "success" : "danger";
            }
            catch (Exception ex)
            {
                TempData["StatusMessage"] = "Erro ao excluir logo. Confira o slot do logo antes de repetir.";
                TempData["StatusType"] = "danger";
                _logger.LogError("Erro ao excluir logo ({ExceptionType}).", ex.GetType().Name);
            }

            return RedirectToAction(nameof(Index));
        }

        private async Task<LogoViewModel> GetLogoBySlotAsync(long slotId)
        {
            try
            {
                var result = await _officialApi.InvokeAsync("logo-get", additionalQuery: $"id={slotId}");
                if (!result.Success || result.ResponseBodyLength > 0 && result.ResponseBytes == null)
                    return CreateEmptyLogo(slotId, readFailed: true);
                if (result.ResponseBytes is not { Length: > 0 } imageBytes)
                    return CreateEmptyLogo(slotId);

                var extension = result.ResponseContentType.ToLowerInvariant() switch
                {
                    "image/jpeg" or "image/jpg" => "jpg",
                    "image/bmp" => "bmp",
                    "image/png" => "png",
                    _ => null
                };
                if (extension == null)
                    return CreateEmptyLogo(slotId, readFailed: true);

                return new LogoViewModel
                {
                    Id = slotId,
                    Base64Image = Convert.ToBase64String(imageBytes),
                    ContentType = result.ResponseContentType,
                    FileName = $"logo_slot_{slotId}.{extension}",
                    Format = extension,
                    HasImage = true
                };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Não foi possível obter o logo do slot {SlotId}.", slotId);
                return CreateEmptyLogo(slotId, readFailed: true);
            }
        }

        private static LogoViewModel CreateEmptyLogo(long slotId, bool readFailed = false)
        {
            return new LogoViewModel
            {
                Id = slotId,
                ReadFailed = readFailed,
                FileName = $"logo_slot_{slotId}.png",
                Format = "png",
                ContentType = "image/png",
                HasImage = false
            };
        }

        private static string GetFileExtension(string? contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType))
                return "png";

            if (contentType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) ||
                contentType.Contains("jpg", StringComparison.OrdinalIgnoreCase))
                return "jpg";

            return contentType.Contains("bmp", StringComparison.OrdinalIgnoreCase) ? "bmp" : "png";
        }

    }
}




