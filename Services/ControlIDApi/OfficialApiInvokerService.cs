using System.Diagnostics;
using System.Text.Json;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Services.Observability;
using Integracao.ControlID.PoC.Services.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Integracao.ControlID.PoC.Services.ControlIDApi
{
    public class OfficialApiInvokerService
    {
        // O intertravamento informa allowed/denied por ação; os indicadores
        // booleanos do simulador não substituem o resultado de cada item.
        private static async ValueTask<bool> HasActionAcknowledgementAsync(
            OfficialApiInvocationResult result, HttpContent? request, CancellationToken cancellationToken)
        {
            if (result.StatusCode != 200 || result.ResponseBodyIsBase64)
                return false;

            try
            {
                using var document = JsonDocument.Parse(result.ResponseBody,
                    new JsonDocumentOptions { AllowDuplicateProperties = false });
                var root = document.RootElement;
                if (!HasPositiveIndicators(root))
                    return false;

                if (!root.TryGetProperty("actions", out var actions))
                    return true;

                if (actions.ValueKind != JsonValueKind.Array || actions.GetArrayLength() == 0 || request == null)
                    return false;

                // Compare a sequência enviada, não apenas o número de respostas positivas.
                using var sent = JsonDocument.Parse(await request.ReadAsByteArrayAsync(cancellationToken),
                    new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (sent.RootElement.ValueKind != JsonValueKind.Object ||
                    !sent.RootElement.TryGetProperty("actions", out var expected) ||
                    expected.ValueKind != JsonValueKind.Array || expected.GetArrayLength() != actions.GetArrayLength())
                    return false;

                foreach (var (item, command) in actions.EnumerateArray().Zip(expected.EnumerateArray()))
                {
                    if (!HasPositiveIndicators(item) ||
                        !item.TryGetProperty("status", out var status) ||
                        status.ValueKind != JsonValueKind.String || !status.ValueEquals("allowed") ||
                        !item.TryGetProperty("action", out var name) || name.ValueKind != JsonValueKind.String ||
                        command.ValueKind != JsonValueKind.Object || !command.TryGetProperty("action", out var target) ||
                        target.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(target.GetString()) ||
                        !name.ValueEquals(target.GetString()))
                        return false;
                }
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static bool HasPositiveIndicators(JsonElement value) =>
            value.ValueKind == JsonValueKind.Object && !value.TryGetProperty("error", out _) &&
            (!value.TryGetProperty("success", out var success) || success.ValueKind == JsonValueKind.True) &&
            (!value.TryGetProperty("executed", out var executed) || executed.ValueKind == JsonValueKind.True);

        internal const string HttpClientName = "ControlID";
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<OfficialApiInvokerService> _logger;
        private readonly ControlIdInputSanitizer _inputSanitizer;
        private readonly OfficialApiCircuitBreaker _circuitBreaker;
        private readonly OfficialApiConcurrencyLimiter _concurrencyLimiter;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly TimeSpan _requestTimeout;
        private readonly int _maxResponseBodyBytes;
        private readonly long _maxStreamingResponseBytes;

        public OfficialApiInvokerService(
            IHttpClientFactory httpClientFactory,
            ILogger<OfficialApiInvokerService> logger,
            ControlIdInputSanitizer inputSanitizer,
            OfficialApiCircuitBreaker circuitBreaker,
            OfficialApiConcurrencyLimiter concurrencyLimiter,
            IHttpContextAccessor httpContextAccessor,
            IConfiguration configuration)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
            _inputSanitizer = inputSanitizer;
            _circuitBreaker = circuitBreaker;
            _concurrencyLimiter = concurrencyLimiter;
            _httpContextAccessor = httpContextAccessor;

            var configuredTimeout = configuration.GetValue<int?>("ControlIDApi:ConnectionTimeoutSeconds") ?? 60;
            _requestTimeout = TimeSpan.FromSeconds(Math.Clamp(configuredTimeout, 5, 300));
            var configuredMaxResponseBytes = configuration.GetValue<int?>("ControlIDApi:MaxResponseBodyBytes") ?? 16 * 1024 * 1024;
            _maxResponseBodyBytes = Math.Clamp(configuredMaxResponseBytes, 64 * 1024, 64 * 1024 * 1024);
            var configuredMaxStreamingBytes = configuration.GetValue<long?>("ControlIDApi:MaxStreamingResponseBytes") ?? 256L * 1024 * 1024;
            _maxStreamingResponseBytes = Math.Clamp(configuredMaxStreamingBytes, 64 * 1024, 1024L * 1024 * 1024);
        }

        /// <summary>
        /// Invoca um endpoint oficial da Access API usando o endereco e o contexto de sessao informados.
        /// </summary>
        /// <param name="endpoint">Metadados do endpoint a ser chamado.</param>
        /// <param name="deviceAddress">Endereco base do equipamento, incluindo esquema e porta quando aplicavel.</param>
        /// <param name="sessionString">Token de sessao oficial exigido por endpoints autenticados.</param>
        /// <param name="additionalQuery">Query string adicional montada pela PoC para filtros ou ids.</param>
        /// <param name="requestBody">Payload bruto ja serializado para o corpo da requisicao.</param>
        /// <returns>Resultado padronizado da chamada, incluindo status, payload e mensagem de erro segura.</returns>
        public Task<OfficialApiInvocationResult> InvokeAsync(
            OfficialApiEndpointDefinition endpoint,
            string deviceAddress,
            string sessionString,
            string additionalQuery,
            string requestBody,
            CancellationToken cancellationToken = default)
        {
            return InvokeCoreAsync(
                endpoint,
                deviceAddress,
                sessionString,
                additionalQuery,
                () => _inputSanitizer.BuildSanitizedContent(endpoint, requestBody),
                cancellationToken,
                null,
                null);
        }

        public Task<OfficialApiInvocationResult> InvokeBinaryAsync(
            OfficialApiEndpointDefinition endpoint,
            string deviceAddress,
            string sessionString,
            string additionalQuery,
            ReadOnlyMemory<byte> requestBody,
            CancellationToken cancellationToken = default)
        {
            if (!string.Equals(endpoint.BodyKind, "binary", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("O endpoint informado não aceita conteúdo binário direto.");

            return InvokeCoreAsync(
                endpoint,
                deviceAddress,
                sessionString,
                additionalQuery,
                () => _inputSanitizer.BuildBinaryContent(requestBody),
                cancellationToken,
                null,
                null);
        }

        public Task<OfficialApiInvocationResult> InvokeToStreamAsync(
            OfficialApiEndpointDefinition endpoint,
            string deviceAddress,
            string sessionString,
            string additionalQuery,
            string requestBody,
            Stream destination,
            Func<OfficialApiStreamMetadata, CancellationToken, ValueTask> onResponseHeaders,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(destination);
            ArgumentNullException.ThrowIfNull(onResponseHeaders);

            return InvokeCoreAsync(
                endpoint,
                deviceAddress,
                sessionString,
                additionalQuery,
                () => _inputSanitizer.BuildSanitizedContent(endpoint, requestBody),
                cancellationToken,
                destination,
                onResponseHeaders);
        }

        private async Task<OfficialApiInvocationResult> InvokeCoreAsync(
            OfficialApiEndpointDefinition endpoint,
            string deviceAddress,
            string sessionString,
            string additionalQuery,
            Func<HttpContent?> contentFactory,
            CancellationToken cancellationToken,
            Stream? responseDestination,
            Func<OfficialApiStreamMetadata, CancellationToken, ValueTask>? onResponseHeaders)
        {
            var result = new OfficialApiInvocationResult();
            var stopwatch = Stopwatch.StartNew();
            var requestUrl = string.Empty;
            var deviceTarget = "unknown-device";

            if (string.IsNullOrWhiteSpace(deviceAddress))
            {
                OperationalMetrics.RecordOfficialApiInvocation(
                    endpoint.Id,
                    endpoint.Method,
                    "blocked_empty_device",
                    null,
                    stopwatch.Elapsed.TotalMilliseconds);

                _logger.LogWarning(
                    OperationalEventIds.OfficialApiInvocationBlocked,
                    "Official API invocation blocked for {EndpointId} because the device address is empty.",
                    endpoint.Id);

                result.ErrorMessage = "Informe o endereco do equipamento.";
                return result;
            }

            if (endpoint.RequiresSession && string.IsNullOrWhiteSpace(sessionString))
            {
                OperationalMetrics.RecordOfficialApiInvocation(
                    endpoint.Id,
                    endpoint.Method,
                    "blocked_missing_session",
                    null,
                    stopwatch.Elapsed.TotalMilliseconds);

                _logger.LogWarning(
                    OperationalEventIds.OfficialApiInvocationBlocked,
                    "Official API invocation blocked for {EndpointId} because no active session was provided.",
                    endpoint.Id);

                result.ErrorMessage = "Esta operacao exige uma sessao ativa.";
                return result;
            }

            using var client = _httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = Timeout.InfiniteTimeSpan;
            var requestAborted = cancellationToken.CanBeCanceled
                ? cancellationToken
                : _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            timeoutSource.CancelAfter(_requestTimeout);
            OfficialApiCircuitBreaker.Receipt? receipt = null;
            var sendStarted = false;
            var responseCompleted = false;

            try
            {
                var normalizedDeviceAddress = _inputSanitizer.NormalizeDeviceAddress(deviceAddress);
                var normalizedSessionString = endpoint.RequiresSession
                    ? _inputSanitizer.NormalizeSessionString(sessionString)
                    : string.Empty;
                var normalizedQuery = _inputSanitizer.NormalizeAdditionalQuery(additionalQuery);
                requestUrl = BuildUrl(normalizedDeviceAddress, endpoint.Path, normalizedSessionString, normalizedQuery);
                deviceTarget = PrivacyLogHelper.PseudonymizeEndpoint(normalizedDeviceAddress);

                timeoutSource.Token.ThrowIfCancellationRequested();
                using var concurrencyLease = await _concurrencyLimiter.AcquireAsync(
                    deviceTarget,
                    timeoutSource.Token);

                timeoutSource.Token.ThrowIfCancellationRequested();
                if (!_circuitBreaker.TryAcquire(endpoint.Id, deviceTarget, out var retryAfter, out receipt))
                {
                    OperationalMetrics.RecordOfficialApiInvocation(
                        endpoint.Id,
                        endpoint.Method,
                        "blocked_circuit_open",
                        StatusCodes.Status503ServiceUnavailable,
                        stopwatch.Elapsed.TotalMilliseconds);

                    _logger.LogWarning(
                        OperationalEventIds.OfficialApiInvocationBlocked,
                        "Official endpoint {EndpointId} blocked by circuit breaker for {DeviceTarget}. RetryAfterSeconds {RetryAfterSeconds}.",
                        PrivacyLogHelper.SanitizeForLog(endpoint.Id),
                        PrivacyLogHelper.SanitizeForLog(deviceTarget),
                        Math.Ceiling(retryAfter.TotalSeconds));

                    result.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    result.ErrorMessage = "Circuito de protecao temporariamente aberto para este equipamento. Tente novamente em instantes.";
                    return result;
                }

                using var request = new HttpRequestMessage(new HttpMethod(endpoint.Method), requestUrl)
                {
                    Content = contentFactory()
                };

                AddCorrelationHeader(request);
                result.RequestUrl = BuildSafeDisplayUrl(requestUrl);

                _logger.LogInformation(
                    OperationalEventIds.OfficialApiInvocationStarted,
                    "Invoking official endpoint {EndpointId} {Method} {Path} against {DeviceTarget}.",
                    PrivacyLogHelper.SanitizeForLog(endpoint.Id),
                    PrivacyLogHelper.SanitizeForLog(endpoint.Method),
                    PrivacyLogHelper.SanitizeForLog(endpoint.Path),
                    PrivacyLogHelper.SanitizeForLog(deviceTarget));

                timeoutSource.Token.ThrowIfCancellationRequested();
                sendStarted = true;
                using var response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeoutSource.Token);
                var responseContentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;

                result.StatusCode = (int)response.StatusCode;
                result.ResponseContentType = responseContentType;
                var hasResponseBody = request.Method != HttpMethod.Head &&
                    result.StatusCode is not (StatusCodes.Status204NoContent or StatusCodes.Status304NotModified);
                if (responseDestination != null && response.IsSuccessStatusCode)
                {
                    if (hasResponseBody && response.Content.Headers.ContentLength > _maxStreamingResponseBytes)
                        throw new InvalidDataException("Response Content-Length exceeds the configured streaming limit.");

                    await onResponseHeaders!(
                        new OfficialApiStreamMetadata(
                            result.StatusCode,
                            responseContentType,
                            response.Content.Headers.ContentLength),
                        timeoutSource.Token);
                    if (hasResponseBody)
                    {
                        var copiedBytes = await OfficialApiResponseBodyReader.CopyToAsync(
                            response.Content,
                            responseDestination,
                            _maxStreamingResponseBytes,
                            timeoutSource.Token);
                        EnsureCompleteBody(response.Content, copiedBytes);
                        result.ResponseBodyLength = copiedBytes;
                    }
                }
                else if (hasResponseBody)
                {
                    var responseBytes = await OfficialApiResponseBodyReader.ReadAsync(
                        response.Content,
                        _maxResponseBodyBytes,
                        timeoutSource.Token);
                    EnsureCompleteBody(response.Content, responseBytes.LongLength);
                    result.ResponseBodyLength = responseBytes.LongLength;

                    if (OfficialApiResponseBodyReader.IsBinaryContentType(responseContentType))
                    {
                        result.ResponseBytes = responseBytes;
                        result.ResponseBodyIsBase64 = true;
                    }
                    else
                    {
                        result.ResponseBody = OfficialApiResponseBodyReader.DecodeText(response.Content, responseBytes);
                    }
                }

                timeoutSource.Token.ThrowIfCancellationRequested();
                responseCompleted = true;
                if (OfficialApiCircuitBreaker.IsTransientStatusCode(result.StatusCode))
                {
                    receipt?.RecordFailure();
                }
                else
                {
                    receipt?.RecordSuccess();
                }

                result.Success = response.IsSuccessStatusCode;
                if (result.Success && endpoint.Id == "execute-actions" && responseDestination == null &&
                    !await HasActionAcknowledgementAsync(result, request.Content, timeoutSource.Token))
                {
                    result.Success = false;
                    result.ErrorMessage = "Comando não confirmado. Confira o equipamento antes de repetir.";
                }

                stopwatch.Stop();
                OperationalMetrics.RecordOfficialApiInvocation(
                    PrivacyLogHelper.SanitizeForLog(endpoint.Id),
                    endpoint.Method,
                    result.Success ? "success" : response.IsSuccessStatusCode ? "unconfirmed" : "http_error",
                    result.StatusCode,
                    stopwatch.Elapsed.TotalMilliseconds);

                _logger.Log(
                    result.Success ? LogLevel.Information : LogLevel.Warning,
                    OperationalEventIds.OfficialApiInvocationCompleted,
                    "Official endpoint {EndpointId} completed with status {StatusCode} in {ElapsedMs} ms. Target {DeviceTarget}. ContentType {ContentType}.",
                    endpoint.Id,
                    result.StatusCode,
                    stopwatch.ElapsedMilliseconds,
                    PrivacyLogHelper.SanitizeForLog(deviceTarget),
                    PrivacyLogHelper.SanitizeForLog(responseContentType));

                return result;
            }
            catch (OfficialApiConcurrencyRejectedException ex)
            {
                stopwatch.Stop();
                result.StatusCode = StatusCodes.Status429TooManyRequests;
                result.ErrorMessage = "O equipamento está processando o limite de operações simultâneas. Tente novamente em instantes.";
                OperationalMetrics.RecordOfficialApiInvocation(
                    endpoint.Id,
                    endpoint.Method,
                    "blocked_concurrency_limit",
                    result.StatusCode,
                    stopwatch.Elapsed.TotalMilliseconds);
                _logger.LogWarning(
                    OperationalEventIds.OfficialApiInvocationBlocked,
                    ex,
                    "Official endpoint {EndpointId} was rejected by the per-device concurrency limit for {DeviceTarget}.",
                    PrivacyLogHelper.SanitizeForLog(endpoint.Id),
                    PrivacyLogHelper.SanitizeForLog(deviceTarget));
                return result;
            }
            catch (InvalidOperationException ex) when (!sendStarted)
            {
                stopwatch.Stop();
                OperationalMetrics.RecordOfficialApiInvocation(
                    endpoint.Id,
                    endpoint.Method,
                    "validation_failure",
                    null,
                    stopwatch.Elapsed.TotalMilliseconds);

                _logger.LogWarning(
                    OperationalEventIds.OfficialApiInvocationFailed,
                    ex,
                    "Validation failure while invoking official endpoint {EndpointId} after {ElapsedMs} ms. Target {DeviceTarget}.",
                    PrivacyLogHelper.SanitizeForLog(endpoint.Id),
                    stopwatch.ElapsedMilliseconds,
                    PrivacyLogHelper.SanitizeForLog(deviceTarget));

                result.ErrorMessage = SecurityTextHelper.NormalizeForDisplay(
                    ex.Message,
                    "Nao foi possivel validar os dados enviados ao endpoint.");
                return result;
            }
            catch (InvalidDataException ex) when (sendStarted)
            {
                stopwatch.Stop();
                result.Success = false;
                result.StatusCode = StatusCodes.Status502BadGateway;
                result.ErrorMessage = "A resposta do equipamento excedeu o limite de tamanho configurado.";
                receipt?.RecordFailure();
                OperationalMetrics.RecordOfficialApiInvocation(
                    endpoint.Id,
                    endpoint.Method,
                    "response_too_large",
                    result.StatusCode,
                    stopwatch.Elapsed.TotalMilliseconds);
                _logger.LogWarning(
                    OperationalEventIds.OfficialApiInvocationFailed,
                    ex,
                    "Official endpoint {EndpointId} exceeded the response limit of {MaxResponseBodyBytes} bytes. Target {DeviceTarget}.",
                    PrivacyLogHelper.SanitizeForLog(endpoint.Id),
                    _maxResponseBodyBytes,
                    PrivacyLogHelper.SanitizeForLog(deviceTarget));
                return result;
            }
            catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
            {
                stopwatch.Stop();
                OperationalMetrics.RecordOfficialApiInvocation(
                    endpoint.Id,
                    endpoint.Method,
                    "cancelled",
                    result.StatusCode == 0 ? null : result.StatusCode,
                    stopwatch.Elapsed.TotalMilliseconds);
                result.ErrorMessage = "A comunicação com o equipamento foi cancelada.";
                return result;
            }
            catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
            {
                stopwatch.Stop();
                if (!sendStarted)
                {
                    result.StatusCode = StatusCodes.Status429TooManyRequests;
                    result.ErrorMessage = "Tempo limite local excedido antes do envio ao equipamento. Tente novamente em instantes.";
                    OperationalMetrics.RecordOfficialApiInvocation(
                        endpoint.Id,
                        endpoint.Method,
                        "blocked_local_timeout",
                        result.StatusCode,
                        stopwatch.Elapsed.TotalMilliseconds);
                    return result;
                }

                receipt?.RecordFailure();
                OperationalMetrics.RecordOfficialApiInvocation(
                    endpoint.Id,
                    endpoint.Method,
                    "timeout",
                    StatusCodes.Status408RequestTimeout,
                    stopwatch.Elapsed.TotalMilliseconds);

                _logger.LogError(
                    OperationalEventIds.OfficialApiInvocationFailed,
                    "Timeout while invoking official endpoint {EndpointId} after {ElapsedMs} ms. Target {DeviceTarget}.",
                    PrivacyLogHelper.SanitizeForLog(endpoint.Id),
                    stopwatch.ElapsedMilliseconds,
                    PrivacyLogHelper.SanitizeForLog(deviceTarget));

                result.ErrorMessage = "Tempo limite excedido ao comunicar com o equipamento.";
                return result;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                if (sendStarted)
                    receipt?.RecordFailure();
                OperationalMetrics.RecordOfficialApiInvocation(
                    endpoint.Id,
                    endpoint.Method,
                    "unexpected_failure",
                    result.StatusCode == 0 ? null : result.StatusCode,
                    stopwatch.Elapsed.TotalMilliseconds);

                _logger.LogError(
                    OperationalEventIds.OfficialApiInvocationFailed,
                    "Unexpected failure ({ExceptionType}) while invoking official endpoint {EndpointId} after {ElapsedMs} ms. Target {DeviceTarget}.",
                    ex.GetType().Name,
                    PrivacyLogHelper.SanitizeForLog(endpoint.Id),
                    stopwatch.ElapsedMilliseconds,
                    PrivacyLogHelper.SanitizeForLog(deviceTarget));

                result.ErrorMessage = SecurityTextHelper.BuildSafeUserMessage("Falha ao invocar o endpoint oficial", ex);
                return result;
            }
            finally
            {
                receipt?.Dispose();
                if (!string.IsNullOrEmpty(result.ErrorMessage))
                    result.Success = false;

                if (!responseCompleted && sendStarted &&
                    !HttpMethods.IsGet(endpoint.Method) && !HttpMethods.IsHead(endpoint.Method) &&
                    !HttpMethods.IsOptions(endpoint.Method))
                {
                    result.ErrorMessage += " O efeito no equipamento não foi confirmado; verifique antes de repetir.";
                }
            }
        }

        private static void EnsureCompleteBody(HttpContent content, long receivedBytes)
        {
            if (content.Headers.ContentLength is { } expectedBytes && receivedBytes != expectedBytes)
                throw new IOException("Response body does not match its declared Content-Length.");
        }

        /// <summary>
        /// Monta a URL final da chamada oficial incluindo sessao e filtros adicionais.
        /// </summary>
        /// <param name="deviceAddress">Endereco base ja normalizado do equipamento.</param>
        /// <param name="path">Path oficial do endpoint catalogado.</param>
        /// <param name="sessionString">Sessao oficial adicionada como query quando necessaria.</param>
        /// <param name="additionalQuery">Query adicional normalizada pela camada de seguranca.</param>
        /// <returns>URL final usada pelo HttpClient.</returns>
        private static string BuildUrl(string deviceAddress, string path, string sessionString, string additionalQuery)
        {
            var queryItems = new List<string>();

            if (!string.IsNullOrWhiteSpace(sessionString))
            {
                queryItems.Add($"session={Uri.EscapeDataString(sessionString)}");
            }

            if (!string.IsNullOrWhiteSpace(additionalQuery))
            {
                queryItems.Add(additionalQuery.TrimStart('?'));
            }

            var queryString = queryItems.Count == 0 ? string.Empty : $"?{string.Join("&", queryItems)}";
            return $"{deviceAddress.TrimEnd('/')}{path}{queryString}";
        }

        private void AddCorrelationHeader(HttpRequestMessage request)
        {
            var httpContext = _httpContextAccessor.HttpContext;
            if (httpContext == null)
                return;

            var correlationId = ObservabilityConstants.GetCorrelationId(httpContext);
            if (string.IsNullOrWhiteSpace(correlationId))
                return;

            request.Headers.TryAddWithoutValidation(
                ObservabilityConstants.CorrelationIdHeaderName,
                correlationId);
        }

        internal static string BuildSafeDisplayUrl(string requestUrl)
        {
            if (!Uri.TryCreate(requestUrl, UriKind.Absolute, out var uri))
                return string.Empty;

            var builder = new UriBuilder(uri)
            {
                UserName = string.Empty,
                Password = string.Empty,
                Fragment = string.Empty,
                Query = MaskSensitiveQuery(uri.Query)
            };

            return builder.Uri.ToString();
        }

        private static string MaskSensitiveQuery(string queryString)
        {
            var query = queryString.TrimStart('?');
            if (string.IsNullOrWhiteSpace(query))
                return string.Empty;

            var sensitiveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "session",
                "password",
                "token",
                "secret",
                "sharedkey",
                "api_key"
            };

            var maskedItems = query
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(item =>
                {
                    var separator = item.IndexOf('=');
                    var name = separator >= 0 ? item[..separator] : item;
                    return sensitiveNames.Contains(Uri.UnescapeDataString(name))
                        ? $"{name}=***"
                        : item;
                });

            return string.Join("&", maskedItems);
        }

    }
}
