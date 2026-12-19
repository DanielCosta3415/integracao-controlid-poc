using System.Text.Json;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.ViewModels.Cards;
using Integracao.ControlID.PoC.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Integracao.ControlID.PoC.Controllers
{
    [Authorize(Roles = AppSecurityRoles.Administrator)]
    public class CardsController : Controller
    {
        private const string ConnectionRequiredMessage = "É necessário conectar-se e autenticar com um equipamento Control iD.";
        private const string CardsQueryErrorPrefix = "Erro ao consultar cartões";
        private const string CreateCardErrorPrefix = "Erro ao criar cartão";
        private const string UpdateCardErrorPrefix = "Erro ao atualizar cartão";
        private const string DeleteCardErrorPrefix = "Erro ao excluir cartão";
        private readonly OfficialControlIdApiService _officialApi;
        private readonly ILogger<CardsController> _logger;

        public CardsController(OfficialControlIdApiService officialApi, ILogger<CardsController> logger)
        {
            _officialApi = officialApi;
            _logger = logger;
        }

        public async Task<IActionResult> Index()
        {
            var model = new CardListViewModel();

            if (!_officialApi.TryGetConnection(out _, out _))
            {
                model.ErrorMessage = ConnectionRequiredMessage;
                return View(model);
            }

            try
            {
                model.Cards = (await LoadCardsAsync())
                    .Select(ToCardViewModel)
                    .OrderBy(card => card.UserId)
                    .ThenBy(card => card.Value)
                    .ToList();

                if (model.Cards.Count == 0)
                    model.ErrorMessage = "Nenhum cartão encontrado.";
            }
            catch (Exception ex)
            {
                model.ErrorMessage = SecurityTextHelper.BuildSafeUserMessage(CardsQueryErrorPrefix, ex);
                _logger.LogError(ex, "Erro ao consultar cartões.");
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
                var card = (await LoadCardsAsync(id.Value)).FirstOrDefault();
                if (card != null)
                    return View(ToCardViewModel(card));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao consultar detalhes do cartão {CardRef}.", PrivacyLogHelper.PseudonymizeIdentifier(id.Value));
            }

            return NotFound();
        }

        public IActionResult Create()
        {
            return View(new CardEditViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(CardEditViewModel model)
        {
            if (!ModelState.IsValid)
                return View(model);

            if (!_officialApi.TryGetConnection(out _, out _))
            {
                ModelState.AddModelError(string.Empty, ConnectionRequiredMessage);
                return View(model);
            }

            try
            {
                var values = BuildCardValues(model);
                var result = await _officialApi.InvokeAsync("create-objects", new
                {
                    @object = "cards",
                    values = new[] { values }
                });

                if (!result.Success)
                {
                    ModelState.AddModelError(string.Empty, WriteFailure(CreateCardErrorPrefix, result.StatusCode));
                    return View(model);
                }

                TempData["StatusMessage"] = "Cartão criado com sucesso!";
                TempData["StatusType"] = "success";
                return RedirectToAction(nameof(Index));
            }
            catch (Exception ex)
            {
                ModelState.AddModelError(string.Empty, WriteFailure(CreateCardErrorPrefix));
                _logger.LogError("Erro ao criar cartão ({ExceptionType}).", ex.GetType().Name);
                return View(model);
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
                var card = (await LoadCardsAsync(id.Value)).FirstOrDefault();
                if (card != null)
                    return View(ToEditViewModel(card));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao buscar cartão {CardRef} para edição.", PrivacyLogHelper.PseudonymizeIdentifier(id.Value));
            }

            return NotFound();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(long id, CardEditViewModel model)
        {
            if (id != model.Id)
                return NotFound();

            if (!ModelState.IsValid)
                return View(model);

            if (!_officialApi.TryGetConnection(out _, out _))
            {
                ModelState.AddModelError(string.Empty, ConnectionRequiredMessage);
                return View(model);
            }

            try
            {
                var values = BuildCardValues(model);
                var result = await _officialApi.InvokeAsync("modify-objects", new
                {
                    @object = "cards",
                    values,
                    where = new { cards = new { id } }
                });

                if (!result.Success)
                {
                    ModelState.AddModelError(string.Empty, WriteFailure(UpdateCardErrorPrefix, result.StatusCode));
                    return View(model);
                }

                TempData["StatusMessage"] = "Cartão atualizado com sucesso!";
                TempData["StatusType"] = "success";
                return RedirectToAction(nameof(Index));
            }
            catch (Exception ex)
            {
                ModelState.AddModelError(string.Empty, WriteFailure(UpdateCardErrorPrefix));
                _logger.LogError("Erro ao atualizar cartão ({ExceptionType}).", ex.GetType().Name);
                return View(model);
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
                var card = (await LoadCardsAsync(id.Value)).FirstOrDefault();
                if (card != null)
                {
                    return View(new CardDeleteViewModel
                    {
                        Id = card.Id,
                        UserId = card.UserId,
                        Value = card.Value
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao buscar cartão {CardRef} para exclusão.", PrivacyLogHelper.PseudonymizeIdentifier(id.Value));
            }

            return NotFound();
        }

        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(long id)
        {
            if (!_officialApi.TryGetConnection(out _, out _))
            {
                TempData["StatusMessage"] = ConnectionRequiredMessage;
                TempData["StatusType"] = "danger";
                return RedirectToAction(nameof(Index));
            }

            try
            {
                var result = await _officialApi.InvokeAsync("destroy-objects", new
                {
                    @object = "cards",
                    where = new { cards = new { id } }
                });

                TempData["StatusMessage"] = result.Success
                    ? "Cartão excluído com sucesso!"
                    : WriteFailure(DeleteCardErrorPrefix, result.StatusCode);
                TempData["StatusType"] = result.Success ? "success" : "danger";
            }
            catch (Exception ex)
            {
                TempData["StatusMessage"] = WriteFailure(DeleteCardErrorPrefix);
                TempData["StatusType"] = "danger";
                _logger.LogError("Erro ao excluir cartão ({ExceptionType}).", ex.GetType().Name);
            }

            return RedirectToAction(nameof(Index));
        }

        private async Task<List<CardRecord>> LoadCardsAsync(long? id = null)
        {
            object payload = id.HasValue
                ? new { @object = "cards", where = new { cards = new { id = id.Value } } }
                : new { @object = "cards" };

            var (result, document) = await _officialApi.InvokeJsonAsync("load-objects", payload);
            if (!result.Success)
                throw new InvalidOperationException(BuildErrorMessage(CardsQueryErrorPrefix, result));

            if (document == null)
                return [];

            return ExtractArray(document.RootElement, "cards")
                .Select(MapCard)
                .OfType<CardRecord>()
                .Where(record => !id.HasValue || record.Id == id.Value)
                .ToList();
        }

        private static Dictionary<string, object?> BuildCardValues(CardEditViewModel model)
        {
            var values = new Dictionary<string, object?>
            {
                ["user_id"] = model.UserId,
                ["value"] = model.Value,
                ["type"] = model.Type,
                ["begin_time"] = ToUnixTime(model.BeginTime),
                ["end_time"] = ToUnixTime(model.EndTime)
            };

            if (!string.IsNullOrWhiteSpace(model.Status))
                values["status"] = model.Status;

            return values;
        }

        private static CardRecord? MapCard(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object || GetNullableInt64(element, "id") is not long id)
                return null;

            return new CardRecord
            {
                Id = id,
                UserId = GetInt64(element, "user_id", "userId"),
                Value = ReadCardField(element, "value"),
                Type = ReadCardField(element, "type"),
                Status = GetString(element, "status"),
                BeginTime = GetNullableInt64(element, "begin_time", "beginTime"),
                EndTime = GetNullableInt64(element, "end_time", "endTime"),
                CreatedAt = GetDateTime(element, "created_at", "createdAt")
            };
        }

        private static CardViewModel ToCardViewModel(CardRecord card)
        {
            return new CardViewModel
            {
                Id = card.Id,
                UserId = card.UserId,
                Value = card.Value,
                Type = card.Type,
                Status = card.Status ?? string.Empty,
                BeginTime = FromUnixTime(card.BeginTime),
                EndTime = FromUnixTime(card.EndTime),
                CreatedAt = card.CreatedAt
            };
        }

        private static CardEditViewModel ToEditViewModel(CardRecord card)
        {
            return new CardEditViewModel
            {
                Id = card.Id,
                UserId = card.UserId,
                Value = card.Value,
                Type = card.Type,
                Status = card.Status ?? string.Empty,
                BeginTime = FromUnixTime(card.BeginTime),
                EndTime = FromUnixTime(card.EndTime)
            };
        }

        private static IEnumerable<JsonElement> ExtractArray(JsonElement root, string propertyName)
        {
            if (root.TryGetProperty(propertyName, out var array) && array.ValueKind == JsonValueKind.Array)
                return array.EnumerateArray();

            return [];
        }

        private static string WriteFailure(string prefix, int status = 0)
        {
            var detail = status > 0 ? $" (HTTP {status})" : string.Empty;
            return $"{prefix}{detail}. O efeito no equipamento não foi confirmado; verifique antes de repetir.";
        }

        private static string BuildErrorMessage(string prefix, OfficialApiInvocationResult result)
        {
            return SecurityTextHelper.BuildApiFailureMessage(result, prefix);
        }

        private static string ReadCardField(JsonElement element, string name)
        {
            if (element.TryGetProperty(name, out var field) &&
                field.ValueKind == JsonValueKind.Number && field.TryGetUInt64(out _))
                return field.GetRawText();

            return GetString(element, name) ?? string.Empty;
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

        private sealed class CardRecord
        {
            public long Id { get; init; }
            public long UserId { get; init; }
            public string Value { get; init; } = string.Empty;
            public string Type { get; init; } = string.Empty;
            public string? Status { get; init; }
            public long? BeginTime { get; init; }
            public long? EndTime { get; init; }
            public DateTime? CreatedAt { get; init; }
        }
    }
}




