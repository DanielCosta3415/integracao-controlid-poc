using System;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Integracao.ControlID.PoC.Services.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Integracao.ControlID.PoC.Middlewares
{
    public class ExceptionHandlingMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<ExceptionHandlingMiddleware> _logger;

        public ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
        {
            _next = next;
            _logger = logger;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            try
            {
                await _next(context);
            }
            catch (Exception ex)
            {
                var correlationId = ObservabilityConstants.GetCorrelationId(context);
                _logger.LogError(
                    OperationalEventIds.UnhandledException,
                    "Falha não tratada ({ExceptionType}). Correlação: {CorrelationId}. Rastreio: {TraceId}.",
                    ex.GetType().Name,
                    Helpers.PrivacyLogHelper.SanitizeForLog(correlationId),
                    Helpers.PrivacyLogHelper.SanitizeForLog(context.TraceIdentifier));

                if (context.Response.HasStarted)
                    throw;

                context.Response.Clear();
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                context.Response.Headers[HeaderNames.CacheControl] = "no-store, no-cache, max-age=0";
                context.Response.Headers[HeaderNames.Pragma] = "no-cache";
                context.Response.Headers[HeaderNames.Expires] = "0";
                var traceId = context.TraceIdentifier;

                if (!ExpectsJson(context.Request))
                {
                    context.Response.ContentType = "text/html; charset=utf-8";
                    var encodedTraceId = HtmlEncoder.Default.Encode(traceId);
                    var encodedCorrelationId = HtmlEncoder.Default.Encode(correlationId);
                    await context.Response.WriteAsync(
                        "<!doctype html><html lang=\"pt-BR\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>Erro interno</title></head>" +
                        "<body><main><h1>Não foi possível confirmar o resultado</h1>" +
                        "<p>Se você enviou uma alteração ou um comando, verifique o estado atual antes de repetir a operação.</p>" +
                        $"<p>Ao solicitar suporte, informe o identificador {encodedTraceId}.</p>" +
                        $"<p>Correlação: {encodedCorrelationId}</p></main></body></html>");
                    return;
                }

                context.Response.ContentType = "application/json; charset=utf-8";

                var errorResponse = new
                {
                    Success = false,
                    Message = "Ocorreu um erro interno no servidor.",
                    TraceId = traceId,
                    CorrelationId = correlationId
                };

                var json = JsonSerializer.Serialize(errorResponse, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = true
                });

                await context.Response.WriteAsync(json);
            }
        }

        private static bool ExpectsJson(HttpRequest request)
        {
            var path = request.Path.Value ?? string.Empty;
            if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                return true;

            path = path.TrimEnd('/');
            if (path.Equals("/push", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("/push/receive", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("/result", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".fcgi", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var acceptsXhtml = false;
            foreach (var mediaType in request.GetTypedHeaders().Accept)
            {
                if (string.Equals(mediaType.MediaType.Value, "text/html", StringComparison.OrdinalIgnoreCase))
                    return mediaType.Quality is 0;

                if (string.Equals(mediaType.MediaType.Value, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
                    acceptsXhtml |= mediaType.Quality is not 0;
            }
            return !acceptsXhtml;
        }
    }
}
