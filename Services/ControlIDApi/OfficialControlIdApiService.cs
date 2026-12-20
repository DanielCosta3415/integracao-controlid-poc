using System.Text.Json;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Services.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Integracao.ControlID.PoC.Services.ControlIDApi
{
    public class OfficialControlIdApiService : IOfficialControlIdApiService
    {
        private const string SessionDeviceAddressKey = "ControlID_DeviceAddress";
        private const string SessionSessionStringKey = "ControlID_SessionString";
        private const string SessionDeviceOriginKey = "ControlID_SessionDeviceOrigin";

        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly OfficialApiCatalogService _catalogService;
        private readonly OfficialApiInvokerService _invokerService;
        private readonly ControlIdInputSanitizer _inputSanitizer;
        private readonly ILogger<OfficialControlIdApiService> _logger;

        public OfficialControlIdApiService(
            IHttpContextAccessor httpContextAccessor,
            OfficialApiCatalogService catalogService,
            OfficialApiInvokerService invokerService,
            ControlIdInputSanitizer inputSanitizer,
            ILogger<OfficialControlIdApiService> logger)
        {
            _httpContextAccessor = httpContextAccessor;
            _catalogService = catalogService;
            _invokerService = invokerService;
            _inputSanitizer = inputSanitizer;
            _logger = logger;
        }

        /// <summary>
        /// Tenta recuperar do contexto HTTP o equipamento e a sessao atualmente em uso pela PoC.
        /// </summary>
        /// <param name="deviceAddress">Saida com o endereco persistido do equipamento.</param>
        /// <param name="sessionString">Saida com a sessao oficial persistida.</param>
        /// <returns>True quando ha uma sessao vinculada ao endereco atual.</returns>
        public bool TryGetConnection(out string deviceAddress, out string sessionString)
        {
            deviceAddress = GetDeviceAddress();
            sessionString = GetSessionStringForDevice(deviceAddress);
            return !string.IsNullOrWhiteSpace(sessionString);
        }

        /// <summary>
        /// Recupera apenas o endereco base do equipamento atualmente salvo na sessao da PoC.
        /// </summary>
        /// <returns>Endereco do equipamento ou string vazia quando nao houver contexto ativo.</returns>
        public string GetDeviceAddress()
        {
            return _httpContextAccessor.HttpContext?.Session.GetString(SessionDeviceAddressKey) ?? string.Empty;
        }

        /// <summary>
        /// Recupera apenas a sessao oficial atualmente salva na PoC.
        /// </summary>
        /// <returns>Token de sessao oficial ou string vazia quando nao houver autenticacao ativa.</returns>
        public string GetSessionString()
        {
            return GetSessionStringForDevice(GetDeviceAddress());
        }

        public string GetSessionStringForDevice(string deviceAddress)
        {
            var session = _httpContextAccessor.HttpContext?.Session;
            var origin = session?.GetString(SessionDeviceOriginKey);
            if (!_inputSanitizer.IsSameOrigin(GetDeviceAddress(), origin) ||
                !_inputSanitizer.IsSameOrigin(deviceAddress, origin))
            {
                return string.Empty;
            }

            return session!.GetString(SessionSessionStringKey) ?? string.Empty;
        }

        // Only the login flow should bind the token returned by the device.
        public void SetDeviceSession(string deviceAddress, string sessionString)
        {
            var origin = _inputSanitizer.NormalizeDeviceAddress(deviceAddress);
            var token = _inputSanitizer.NormalizeSessionString(sessionString);
            var session = _httpContextAccessor.HttpContext?.Session
                ?? throw new InvalidOperationException("A sessao HTTP nao esta disponivel.");
            if (token.Length == 0 || !_inputSanitizer.IsSameOrigin(GetDeviceAddress(), origin))
                throw new InvalidOperationException("A sessao oficial nao corresponde ao equipamento conectado.");

            session.SetString(SessionDeviceOriginKey, origin);
            session.SetString(SessionSessionStringKey, token);
            DeviceFormContext.Renew(session);
        }

        public void ClearDeviceSession()
        {
            var session = _httpContextAccessor.HttpContext?.Session;
            session?.Remove(SessionSessionStringKey);
            session?.Remove(SessionDeviceOriginKey);
        }

        public void InvalidateDeviceSessionOnDestinationChange(string deviceAddress)
        {
            if (string.IsNullOrWhiteSpace(GetSessionStringForDevice(deviceAddress)))
                ClearDeviceSession();
        }

        /// <summary>
        /// Invoca um endpoint oficial usando o contexto atual armazenado na sessao da PoC.
        /// </summary>
        /// <param name="endpointId">Identificador do endpoint oficial registrado no catalogo.</param>
        /// <param name="payload">Payload opcional que sera serializado para JSON quando necessario.</param>
        /// <param name="additionalQuery">Query string extra aplicada a chamada oficial.</param>
        /// <returns>Resultado normalizado da invocacao.</returns>
        public async Task<OfficialApiInvocationResult> InvokeAsync(
            string endpointId,
            object? payload = null,
            string additionalQuery = "",
            CancellationToken cancellationToken = default)
        {
            return await InvokeDirectAsync(endpointId, GetDeviceAddress(), GetSessionString(), payload, additionalQuery, cancellationToken);
        }

        public async Task<OfficialApiInvocationResult> InvokeBinaryAsync(
            string endpointId,
            ReadOnlyMemory<byte> payload,
            string additionalQuery = "",
            CancellationToken cancellationToken = default)
        {
            var endpoint = _catalogService.GetById(endpointId);
            if (endpoint == null)
            {
                return new OfficialApiInvocationResult
                {
                    ErrorMessage = $"Endpoint oficial '{endpointId}' não encontrado."
                };
            }

            return await _invokerService.InvokeBinaryAsync(
                endpoint,
                GetDeviceAddress(),
                GetSessionString(),
                additionalQuery,
                payload,
                cancellationToken);
        }

        public async Task<OfficialApiInvocationResult> InvokeToStreamAsync(
            string endpointId,
            Stream destination,
            Func<OfficialApiStreamMetadata, CancellationToken, ValueTask> onResponseHeaders,
            object? payload = null,
            string additionalQuery = "",
            CancellationToken cancellationToken = default)
        {
            var endpoint = _catalogService.GetById(endpointId);
            if (endpoint == null)
            {
                return new OfficialApiInvocationResult
                {
                    ErrorMessage = $"Endpoint oficial '{endpointId}' não encontrado."
                };
            }

            return await _invokerService.InvokeToStreamAsync(
                endpoint,
                GetDeviceAddress(),
                GetSessionString(),
                additionalQuery,
                SerializePayload(payload),
                destination,
                onResponseHeaders,
                cancellationToken);
        }

        /// <summary>
        /// Invoca um endpoint oficial com endereco e sessao informados manualmente.
        /// </summary>
        /// <param name="endpointId">Identificador do endpoint oficial registrado no catalogo.</param>
        /// <param name="deviceAddress">Endereco do equipamento alvo.</param>
        /// <param name="sessionString">Sessao oficial usada na chamada, quando necessaria.</param>
        /// <param name="payload">Payload opcional que sera serializado para JSON quando necessario.</param>
        /// <param name="additionalQuery">Query string extra aplicada a chamada oficial.</param>
        /// <returns>Resultado normalizado da invocacao.</returns>
        public async Task<OfficialApiInvocationResult> InvokeDirectAsync(
            string endpointId,
            string deviceAddress,
            string sessionString = "",
            object? payload = null,
            string additionalQuery = "",
            CancellationToken cancellationToken = default)
        {
            return await InvokeCoreAsync(endpointId, deviceAddress, sessionString, payload, additionalQuery,
                GetPaging(endpointId), cancellationToken);
        }

        private async Task<OfficialApiInvocationResult> InvokeCoreAsync(
            string endpointId, string deviceAddress, string sessionString, object? payload,
            string additionalQuery, (HttpContext Context, int Page)? paging, CancellationToken cancellationToken)
        {
            var endpoint = _catalogService.GetById(endpointId);
            if (endpoint == null)
            {
                _logger.LogWarning(
                    "Official API orchestration failed because endpoint {EndpointId} is not registered in the catalog.",
                    endpointId);

                return new OfficialApiInvocationResult
                {
                    ErrorMessage = $"Endpoint oficial '{endpointId}' nao encontrado."
                };
            }

            var serializedPayload = SerializePayload(payload);
            if (paging is { } window)
                serializedPayload = OfficialObjectPaging.ApplyRequest(serializedPayload, window.Page);

            return await _invokerService.InvokeAsync(
                endpoint,
                deviceAddress,
                string.Equals(sessionString, GetSessionStringForDevice(deviceAddress), StringComparison.Ordinal)
                    ? sessionString
                    : string.Empty,
                additionalQuery,
                serializedPayload,
                cancellationToken);
        }

        /// <summary>
        /// Invoca um endpoint oficial usando o contexto atual da PoC e tenta parsear o retorno como JSON.
        /// </summary>
        /// <param name="endpointId">Identificador do endpoint oficial registrado no catalogo.</param>
        /// <param name="payload">Payload opcional que sera serializado para JSON quando necessario.</param>
        /// <param name="additionalQuery">Query string extra aplicada a chamada oficial.</param>
        /// <returns>Tupla com o resultado bruto e o documento JSON quando o parse for possivel.</returns>
        public async Task<(OfficialApiInvocationResult Result, OfficialApiJsonPayload? Document)> InvokeJsonAsync(
            string endpointId,
            object? payload = null,
            string additionalQuery = "",
            CancellationToken cancellationToken = default)
        {
            return await InvokeJsonDirectAsync(endpointId, GetDeviceAddress(), GetSessionString(), payload, additionalQuery, cancellationToken);
        }

        /// <summary>
        /// Invoca um endpoint oficial e tenta materializar o retorno em JSON para fluxos que dependem de parse estruturado.
        /// </summary>
        /// <param name="endpointId">Identificador do endpoint oficial registrado no catalogo.</param>
        /// <param name="deviceAddress">Endereco do equipamento alvo.</param>
        /// <param name="sessionString">Sessao oficial usada na chamada, quando necessaria.</param>
        /// <param name="payload">Payload opcional que sera serializado para JSON quando necessario.</param>
        /// <param name="additionalQuery">Query string extra aplicada a chamada oficial.</param>
        /// <returns>Tupla contendo o resultado original e o documento JSON parseado quando possivel.</returns>
        public async Task<(OfficialApiInvocationResult Result, OfficialApiJsonPayload? Document)> InvokeJsonDirectAsync(
            string endpointId,
            string deviceAddress,
            string sessionString = "",
            object? payload = null,
            string additionalQuery = "",
            CancellationToken cancellationToken = default)
            => await ReadJsonAsync(endpointId, deviceAddress, sessionString, payload, additionalQuery, cancellationToken);

        internal static void RequireObjectArray(JsonElement root, string name, bool requireId = false)
        {
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("error", out _) ||
                root.EnumerateObject().Count(field => field.NameEquals(name)) != 1 ||
                root.GetProperty(name).ValueKind != JsonValueKind.Array)
                throw new JsonException("Coleção de registros inválida.");

            // Verifique também o registro extra da paginação antes de escolher uma linha por ID.
            var seen = new HashSet<long>();
            foreach (var row in root.GetProperty(name).EnumerateArray())
            {
                var id = ReadIdentity(row, requireId);
                if (id.HasValue ? !seen.Add(id.Value) : requireId)
                    throw new JsonException("Identidade de registro inválida.");
            }
        }

        private static long? ReadIdentity(JsonElement row, bool requireCanonicalName)
        {
            if (row.ValueKind != JsonValueKind.Object)
                return null;

            JsonElement value = default;
            foreach (var field in row.EnumerateObject())
            {
                if (!field.Name.Equals("id", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (value.ValueKind != JsonValueKind.Undefined || (requireCanonicalName && !field.NameEquals("id")))
                    throw new JsonException("Campo de identificação ambíguo.");
                value = field.Value;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
                return number;
            if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out number))
                return number;
            return null;
        }

        internal Task<(OfficialApiInvocationResult Result, JsonElement Rows)> LoadValidatedObjectsAsync(
            object payload, string name, CancellationToken cancellationToken = default)
            => LoadValidatedObjectsDirectAsync(GetDeviceAddress(), GetSessionString(), payload, name, cancellationToken);

        internal async Task<(OfficialApiInvocationResult Result, JsonElement Rows)> LoadValidatedObjectsDirectAsync(
            string deviceAddress, string sessionString, object payload, string name, CancellationToken cancellationToken)
        {
            var (result, document) = await ReadJsonAsync("load-objects", deviceAddress, sessionString, payload, "", cancellationToken, root =>
            {
                RequireObjectArray(root, name);
                return name;
            });
            if (!result.Success)
                return (result, default);
            if (document == null)
                throw new InvalidOperationException("Consulta indisponível. O equipamento não confirmou a coleção solicitada.");

            return (result, document.RootElement.GetProperty(name));
        }

        internal Task<(OfficialApiInvocationResult Result, OfficialApiJsonPayload? Document)> LoadValidatedObjectsAsync(
            object payload, Func<JsonElement, string> validate)
            => ReadJsonAsync("load-objects", GetDeviceAddress(), GetSessionString(), payload, "", default, validate);

        private async Task<(OfficialApiInvocationResult Result, OfficialApiJsonPayload? Document)> ReadJsonAsync(
            string endpointId, string deviceAddress, string sessionString, object? payload, string additionalQuery,
            CancellationToken cancellationToken, Func<JsonElement, string>? validate = null)
        {
            var paging = GetPaging(endpointId);
            var result = await InvokeCoreAsync(endpointId, deviceAddress, sessionString, payload, additionalQuery,
                paging, cancellationToken);

            if (!result.Success || result.ResponseBodyIsBase64 || string.IsNullOrWhiteSpace(result.ResponseBody) ||
                (validate != null && result.StatusCode != StatusCodes.Status200OK))
            {
                return (result, null);
            }

            try
            {
                using var document = JsonDocument.Parse(result.ResponseBody);
                // Valide também o registro extra antes de descartá-lo na paginação.
                var collection = validate?.Invoke(document.RootElement);
                var payloadDocument = new OfficialApiJsonPayload(document.RootElement.Clone());
                if (paging is { } window)
                    payloadDocument = OfficialObjectPaging.ApplyResponse(payloadDocument, window.Page, window.Context, collection);

                return (result, payloadDocument);
            }
            catch (JsonException)
            {
                _logger.LogWarning(
                    "Official endpoint {EndpointId} returned a non-JSON or invalid payload. Status {StatusCode}.",
                    endpointId,
                    result.StatusCode);
                return (result, null);
            }
        }

        private static string SerializePayload(object? payload)
        {
            return payload switch
            {
                null => string.Empty,
                string stringPayload => stringPayload,
                _ => JsonSerializer.Serialize(payload)
            };
        }

        private (HttpContext Context, int Page)? GetPaging(string endpointId)
        {
            var httpContext = _httpContextAccessor.HttpContext;
            if (endpointId != "load-objects" || httpContext == null || !HttpMethods.IsGet(httpContext.Request.Method))
                return null;

            // Keep the bounded first window on single-record screens even after navigation from a list.
            var action = httpContext.Request.RouteValues["action"] as string;
            var page = (action is null || action.Equals("Index", StringComparison.OrdinalIgnoreCase)) &&
                int.TryParse(httpContext.Request.Query["page"], out var requestedPage)
                ? OfficialObjectPaging.NormalizePage(requestedPage)
                : 1;
            return (httpContext, page);
        }
    }
}
