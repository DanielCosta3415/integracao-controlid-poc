using System.Text.Json;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.ViewModels.BiometricTemplates;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Integracao.ControlID.PoC.Controllers
{
    [Authorize(Roles = AppSecurityRoles.Administrator)]
    public class BiometricTemplatesController : Controller
    {
        private const string UnconfirmedWrite = "Confira a lista de templates antes de repetir.";
        private readonly OfficialControlIdApiService _officialApi;
        private readonly ILogger<BiometricTemplatesController> _logger;

        public BiometricTemplatesController(OfficialControlIdApiService officialApi, ILogger<BiometricTemplatesController> logger)
        {
            _officialApi = officialApi;
            _logger = logger;
        }

        public async Task<IActionResult> Index()
        {
            var model = new BiometricTemplateListViewModel();

            if (!_officialApi.TryGetConnection(out _, out _))
            {
                model.ErrorMessage = "É necessário conectar-se e autenticar com um equipamento Control iD.";
                return View(model);
            }

            try
            {
                model.Templates = (await LoadTemplatesAsync())
                    .Select(ToTemplateViewModel)
                    .OrderBy(template => template.UserId)
                    .ThenBy(template => template.Id)
                    .ToList();
            }
            catch (Exception ex)
            {
                model.ErrorMessage = "Erro ao consultar templates biométricos. Verifique a conexão antes de tentar novamente.";
                _logger.LogError("Erro ao consultar templates biométricos ({ExceptionType}).", ex.GetType().Name);
            }

            return View(model);
        }

        public async Task<IActionResult> Details(long? id)
        {
            if (id == null)
                return NotFound();

            if (!_officialApi.TryGetConnection(out _, out _))
                return NotFound();

            try
            {
                var template = (await LoadTemplatesAsync(id.Value, includeContent: true)).FirstOrDefault();
                if (template != null)
                    return View(ToTemplateViewModel(template));
            }
            catch (Exception ex)
            {
                _logger.LogError("Erro ao consultar detalhes do template biométrico ({ExceptionType}).", ex.GetType().Name);
            }

            return NotFound();
        }

        public IActionResult Create()
        {
            return View(new BiometricTemplateEditViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(BiometricTemplateEditViewModel model)
        {
            if (!ModelState.IsValid)
                return RedisplayWithoutTemplate(model);

            if (!_officialApi.TryGetConnection(out _, out _))
            {
                ModelState.AddModelError(string.Empty, "É necessário conectar-se e autenticar com um equipamento Control iD.");
                return RedisplayWithoutTemplate(model);
            }

            try
            {
                var values = BuildTemplateValues(model);
                var result = await _officialApi.InvokeAsync("create-objects", new
                {
                    @object = "templates",
                    values = new[] { values }
                });

                if (!result.Success)
                {
                    ModelState.AddModelError(string.Empty, "Erro ao criar template biométrico. " + UnconfirmedWrite);
                    return RedisplayWithoutTemplate(model);
                }

                TempData["StatusMessage"] = "Template biométrico criado com sucesso!";
                TempData["StatusType"] = "success";
                return RedirectToAction(nameof(Index));
            }
            catch (Exception ex)
            {
                ModelState.AddModelError(string.Empty, "Erro ao criar template biométrico. " + UnconfirmedWrite);
                _logger.LogError("Erro ao criar template biométrico ({ExceptionType}).", ex.GetType().Name);
                return RedisplayWithoutTemplate(model);
            }
        }

        public async Task<IActionResult> Edit(long? id)
        {
            if (id == null)
                return NotFound();

            if (!_officialApi.TryGetConnection(out _, out _))
                return NotFound();

            try
            {
                var template = (await LoadTemplatesAsync(id.Value, includeContent: true)).FirstOrDefault();
                if (template != null)
                    return View(ToEditViewModel(template));
            }
            catch (Exception ex)
            {
                _logger.LogError("Erro ao buscar template para edição ({ExceptionType}).", ex.GetType().Name);
            }

            return NotFound();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(long id, BiometricTemplateEditViewModel model)
        {
            if (id != model.Id)
                return NotFound();

            if (!ModelState.IsValid)
                return RedisplayWithoutTemplate(model);

            if (!_officialApi.TryGetConnection(out _, out _))
            {
                ModelState.AddModelError(string.Empty, "É necessário conectar-se e autenticar com um equipamento Control iD.");
                return RedisplayWithoutTemplate(model);
            }

            try
            {
                var values = BuildTemplateValues(model);
                var result = await _officialApi.InvokeAsync("modify-objects", new
                {
                    @object = "templates",
                    values,
                    where = new { templates = new { id } }
                });

                if (!result.Success)
                {
                    ModelState.AddModelError(string.Empty, "Erro ao atualizar template biométrico. " + UnconfirmedWrite);
                    return RedisplayWithoutTemplate(model);
                }

                TempData["StatusMessage"] = "Template biométrico atualizado com sucesso!";
                TempData["StatusType"] = "success";
                return RedirectToAction(nameof(Index));
            }
            catch (Exception ex)
            {
                ModelState.AddModelError(string.Empty, "Erro ao atualizar template biométrico. " + UnconfirmedWrite);
                _logger.LogError("Erro ao atualizar template biométrico ({ExceptionType}).", ex.GetType().Name);
                return RedisplayWithoutTemplate(model);
            }
        }

        public async Task<IActionResult> Delete(long? id)
        {
            if (id == null)
                return NotFound();

            if (!_officialApi.TryGetConnection(out _, out _))
                return NotFound();

            try
            {
                var template = (await LoadTemplatesAsync(id.Value)).FirstOrDefault();
                if (template != null)
                {
                    return View(new BiometricTemplateDeleteViewModel
                    {
                        Id = template.Id,
                        UserId = template.UserId
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError("Erro ao buscar template para exclusão ({ExceptionType}).", ex.GetType().Name);
            }

            return NotFound();
        }

        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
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
                var result = await _officialApi.InvokeAsync("destroy-objects", new
                {
                    @object = "templates",
                    where = new { templates = new { id } }
                });

                TempData["StatusMessage"] = result.Success
                    ? "Template biométrico excluído com sucesso!"
                    : "Erro ao excluir template biométrico. " + UnconfirmedWrite;
                TempData["StatusType"] = result.Success ? "success" : "danger";
            }
            catch (Exception ex)
            {
                TempData["StatusMessage"] = "Erro ao excluir template biométrico. " + UnconfirmedWrite;
                TempData["StatusType"] = "danger";
                _logger.LogError("Erro ao excluir template biométrico ({ExceptionType}).", ex.GetType().Name);
            }

            return RedirectToAction(nameof(Index));
        }

        private ViewResult RedisplayWithoutTemplate(BiometricTemplateEditViewModel model)
        {
            // Razor prioriza o valor enviado sobre o modelo. Preserve os erros, não o conteúdo.
            model.Template = string.Empty;
            ModelState.SetModelValue(nameof(model.Template), string.Empty, string.Empty);
            return View(model);
        }

        private async Task<List<BiometricTemplateRecord>> LoadTemplatesAsync(long? id = null, bool includeContent = false)
        {
            object payload = id.HasValue
                ? new { @object = "templates", where = new { templates = new { id = id.Value } } }
                : new { @object = "templates" };

            var (result, document) = await _officialApi.LoadValidatedObjectsAsync(payload, ValidateTemplates);
            if (result.StatusCode != StatusCodes.Status200OK || document == null)
                throw new InvalidOperationException("Consulta biométrica não confirmada.");

            var records = new List<BiometricTemplateRecord>();
            foreach (var row in document.RootElement.GetProperty("templates").EnumerateArray())
            {
                var key = GetInt64(row, "id");
                if (!id.HasValue || id.Value == key)
                    records.Add(MapTemplate(row, key, includeContent));
            }
            return records;
        }

        private static string ValidateTemplates(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("error", out _) ||
                root.EnumerateObject().Count(field => field.NameEquals("templates")) != 1 ||
                root.GetProperty("templates").ValueKind != JsonValueKind.Array)
                throw new JsonException("Coleção de templates inválida.");

            // Não publique uma página parcial nem escolha arbitrariamente um ID duplicado.
            var seen = new HashSet<long>();
            foreach (var row in root.GetProperty("templates").EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object ||
                    row.EnumerateObject().Count(field => field.NameEquals("id")) != 1 ||
                    GetNullableInt64(row, "id") is not long key || !seen.Add(key))
                    throw new JsonException("Identidade de template inválida.");
            }
            return "templates";
        }

        private static Dictionary<string, object?> BuildTemplateValues(BiometricTemplateEditViewModel model)
        {
            return new Dictionary<string, object?>
            {
                ["user_id"] = model.UserId,
                ["template"] = model.Template,
                ["type"] = model.Type,
                ["finger_position"] = model.FingerPosition,
                ["finger_type"] = model.FingerType,
                ["begin_time"] = ToUnixTime(model.BeginTime),
                ["end_time"] = ToUnixTime(model.EndTime)
            };
        }

        private static BiometricTemplateRecord MapTemplate(JsonElement element, long id, bool includeContent)
        {
            return new BiometricTemplateRecord
            {
                Id = id,
                UserId = GetInt64(element, "user_id", "userId"),
                Template = includeContent ? GetString(element, "template") ?? string.Empty : string.Empty,
                Type = GetInt32(element, "type"),
                FingerPosition = GetInt32(element, "finger_position", "fingerPosition"),
                FingerType = GetInt32(element, "finger_type", "fingerType"),
                BeginTime = GetNullableInt64(element, "begin_time", "beginTime"),
                EndTime = GetNullableInt64(element, "end_time", "endTime"),
                CreatedAt = GetDateTime(element, "created_at", "createdAt")
            };
        }

        private static BiometricTemplateViewModel ToTemplateViewModel(BiometricTemplateRecord template)
        {
            return new BiometricTemplateViewModel
            {
                Id = template.Id,
                UserId = template.UserId,
                Template = template.Template,
                Type = template.Type,
                FingerPosition = template.FingerPosition,
                FingerType = template.FingerType,
                BeginTime = FromUnixTime(template.BeginTime),
                EndTime = FromUnixTime(template.EndTime),
                CreatedAt = template.CreatedAt
            };
        }

        private static BiometricTemplateEditViewModel ToEditViewModel(BiometricTemplateRecord template)
        {
            return new BiometricTemplateEditViewModel
            {
                Id = template.Id,
                UserId = template.UserId,
                Template = template.Template,
                Type = template.Type,
                FingerPosition = template.FingerPosition,
                FingerType = template.FingerType,
                BeginTime = FromUnixTime(template.BeginTime),
                EndTime = FromUnixTime(template.EndTime)
            };
        }

        private static string? GetString(JsonElement element, params string[] propertyNames)
        {
            foreach (var propertyName in propertyNames)
            {
                if (element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String)
                    return property.GetString();
            }

            return null;
        }

        private static long GetInt64(JsonElement element, params string[] propertyNames)
        {
            foreach (var propertyName in propertyNames)
            {
                if (element.TryGetProperty(propertyName, out var property))
                {
                    if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var number))
                        return number;

                    if (property.ValueKind == JsonValueKind.String && long.TryParse(property.GetString(), out number))
                        return number;
                }
            }

            return 0;
        }

        private static long? GetNullableInt64(JsonElement element, params string[] propertyNames)
        {
            foreach (var propertyName in propertyNames)
            {
                if (element.TryGetProperty(propertyName, out var property))
                {
                    if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var number))
                        return number;

                    if (property.ValueKind == JsonValueKind.String && long.TryParse(property.GetString(), out number))
                        return number;
                }
            }

            return null;
        }

        private static int GetInt32(JsonElement element, params string[] propertyNames)
        {
            foreach (var propertyName in propertyNames)
            {
                if (element.TryGetProperty(propertyName, out var property))
                {
                    if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number))
                        return number;

                    if (property.ValueKind == JsonValueKind.String && int.TryParse(property.GetString(), out number))
                        return number;
                }
            }

            return 0;
        }

        private static DateTime? GetDateTime(JsonElement element, params string[] propertyNames)
        {
            foreach (var propertyName in propertyNames)
            {
                if (element.TryGetProperty(propertyName, out var property) &&
                    property.ValueKind == JsonValueKind.String &&
                    DateTime.TryParse(property.GetString(), out var parsed))
                {
                    return parsed;
                }
            }

            return null;
        }

        private static DateTime? FromUnixTime(long? value)
        {
            return value.HasValue ? DateTimeOffset.FromUnixTimeSeconds(value.Value).LocalDateTime : null;
        }

        private static long? ToUnixTime(DateTime? value)
        {
            return value.HasValue ? new DateTimeOffset(value.Value).ToUnixTimeSeconds() : null;
        }

        private sealed class BiometricTemplateRecord
        {
            public long Id { get; init; }
            public long UserId { get; init; }
            public string Template { get; init; } = string.Empty;
            public int Type { get; init; }
            public int FingerPosition { get; init; }
            public int FingerType { get; init; }
            public long? BeginTime { get; init; }
            public long? EndTime { get; init; }
            public DateTime? CreatedAt { get; init; }
        }
    }
}




