using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.ViewModels.OfficialApi;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Integracao.ControlID.PoC.Controllers
{
    public class OfficialApiController : Controller
    {
        private readonly OfficialApiCatalogService _catalogService;
        private readonly OfficialApiContractDocumentationService _documentationService;
        private readonly OfficialApiInvokerService _invokerService;
        private readonly OfficialControlIdApiService _officialApi;

        public OfficialApiController(
            OfficialApiCatalogService catalogService,
            OfficialApiContractDocumentationService documentationService,
            OfficialApiInvokerService invokerService,
            OfficialControlIdApiService officialApi)
        {
            _catalogService = catalogService;
            _documentationService = documentationService;
            _invokerService = invokerService;
            _officialApi = officialApi;
        }

        public IActionResult Index(string? category = null, string? method = null, string? direction = null, string? session = null)
        {
            var allEndpoints = _catalogService.GetAll();
            IEnumerable<OfficialApiEndpointDefinition> filteredEndpoints = allEndpoints;

            if (!string.IsNullOrWhiteSpace(category))
            {
                filteredEndpoints = filteredEndpoints
                    .Where(endpoint => endpoint.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(method))
            {
                filteredEndpoints = filteredEndpoints
                    .Where(endpoint => endpoint.Method.Equals(method, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(direction))
            {
                filteredEndpoints = filteredEndpoints
                    .Where(endpoint => endpoint.Direction.Equals(direction, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(session))
            {
                filteredEndpoints = session switch
                {
                    "required" => filteredEndpoints.Where(endpoint => endpoint.RequiresSession),
                    "optional" => filteredEndpoints.Where(endpoint => !endpoint.RequiresSession),
                    _ => filteredEndpoints
                };
            }

            var endpoints = filteredEndpoints.ToList();

            var model = new OfficialApiIndexViewModel
            {
                SelectedCategory = category ?? string.Empty,
                SelectedMethod = method ?? string.Empty,
                SelectedDirection = direction ?? string.Empty,
                SelectedSessionFilter = session ?? string.Empty,
                Categories = _catalogService.GetCategories(),
                Methods = _catalogService.GetMethods(),
                Directions = _catalogService.GetDirections(),
                Endpoints = endpoints
            };

            return View(model);
        }

        [HttpGet]
        [Authorize(Roles = AppSecurityRoles.Administrator)]
        public IActionResult Invoke(string id)
        {
            var endpoint = _catalogService.GetById(id);
            if (endpoint == null)
                return NotFound();

            // O login manual pode ser o primeiro envio, antes de selecionar um equipamento.
            DeviceFormContext.EnsureInitialized(HttpContext.Session);
            return View(BuildInvokeViewModel(endpoint));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = AppSecurityRoles.Administrator)]
        [CatalogSubmission]
        public async Task<IActionResult> Invoke(OfficialApiInvokeViewModel model)
        {
            var endpoint = _catalogService.GetById(model.EndpointId);
            if (endpoint == null)
                return NotFound();

            model.SessionString = string.Empty;
            model.Endpoint = endpoint;
            model.Contract = _documentationService.Build(endpoint);

            if (!ModelState.IsValid)
            {
                model.ErrorMessage = "Revise os dados informados antes de invocar o endpoint.";
                return View(model);
            }

            if (!endpoint.Invokable)
            {
                model.ErrorMessage = "Este endpoint é um callback do equipamento para o servidor. Consulte a implementação local desta PoC.";
                return View(model);
            }

            var additionalQuery = model.AdditionalQuery?.Trim().TrimStart('?');
            if (QueryHelpers.ParseQuery(additionalQuery).Keys.Any(key =>
                string.Equals(key.Trim(), "session", StringComparison.OrdinalIgnoreCase)))
            {
                model.AdditionalQuery = string.Empty;
                ModelState.Remove(nameof(model.AdditionalQuery));
                model.ErrorMessage = "A sessao oficial e gerenciada pelo servidor.";
                return View(model);
            }

            model.Result = await _invokerService.InvokeAsync(
                endpoint,
                model.DeviceAddress,
                endpoint.RequiresSession ? _officialApi.GetSessionStringForDevice(model.DeviceAddress) : string.Empty,
                model.AdditionalQuery ?? string.Empty,
                model.RequestBody ?? string.Empty,
                HttpContext.RequestAborted);

            if (!string.IsNullOrWhiteSpace(model.Result.ErrorMessage))
                model.ErrorMessage = model.Result.ErrorMessage;

            return View(model);
        }

        private OfficialApiInvokeViewModel BuildInvokeViewModel(OfficialApiEndpointDefinition endpoint)
        {
            return new OfficialApiInvokeViewModel
            {
                EndpointId = endpoint.Id,
                Endpoint = endpoint,
                Contract = _documentationService.Build(endpoint),
                DeviceAddress = _officialApi.GetDeviceAddress(),
                RequestBody = endpoint.SamplePayload
            };
        }
    }
}

