using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Services.Callbacks
{
    public sealed class CallbackSignatureValidator
    {
        private readonly CallbackSecurityOptions _options;
        private readonly ILogger<CallbackSignatureValidator> _logger;
        private readonly TimeProvider _timeProvider;
        private readonly Dictionary<string, DateTimeOffset> _seenNonces = new(StringComparer.Ordinal);
        // Desempate ordinal: reservas distintas podem vencer no mesmo instante.
        private readonly SortedSet<(DateTimeOffset ExpiresAt, string Nonce)> _nonceExpirations = new(
            Comparer<(DateTimeOffset ExpiresAt, string Nonce)>.Create(static (left, right) =>
            {
                var order = left.ExpiresAt.CompareTo(right.ExpiresAt);
                return order != 0 ? order : StringComparer.Ordinal.Compare(left.Nonce, right.Nonce);
            }));
        private readonly object _nonceGate = new();

        public CallbackSignatureValidator(
            IOptions<CallbackSecurityOptions> options,
            ILogger<CallbackSignatureValidator> logger,
            TimeProvider? timeProvider = null)
        {
            _options = options.Value;
            _logger = logger;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public CallbackSignatureValidationResult Validate(HttpRequest request, string body)
        {
            return Validate(request, Encoding.UTF8.GetBytes(body ?? string.Empty));
        }

        public CallbackSignatureValidationResult Validate(HttpRequest request, ReadOnlySpan<byte> body)
        {
            if (!_options.RequireSignedRequests)
                return CallbackSignatureValidationResult.Allow();

            if (string.IsNullOrWhiteSpace(_options.SharedKey))
                return CallbackSignatureValidationResult.Reject(StatusCodes.Status500InternalServerError, "Callback signature security is misconfigured.");

            var signatureHeaderName = GetHeaderName(_options.SignatureHeaderName, "X-ControlID-Signature");
            var timestampHeaderName = GetHeaderName(_options.TimestampHeaderName, "X-ControlID-Timestamp");
            var nonceHeaderName = GetHeaderName(_options.NonceHeaderName, "X-ControlID-Nonce");

            var signature = request.Headers[signatureHeaderName].ToString();
            var timestamp = request.Headers[timestampHeaderName].ToString();
            var nonce = request.Headers[nonceHeaderName].ToString();

            if (string.IsNullOrWhiteSpace(signature) ||
                string.IsNullOrWhiteSpace(timestamp) ||
                string.IsNullOrWhiteSpace(nonce))
            {
                return CallbackSignatureValidationResult.Reject(StatusCodes.Status401Unauthorized, "Callback signature headers are missing.");
            }

            if (!TryParseTimestamp(timestamp, out var requestTimestamp))
                return CallbackSignatureValidationResult.Reject(StatusCodes.Status401Unauthorized, "Callback timestamp is invalid.");

            var maxSkew = TimeSpan.FromSeconds(Math.Clamp(_options.MaxClockSkewSeconds, 30, 3600));
            var now = _timeProvider.GetUtcNow();
            if (requestTimestamp < now.Subtract(maxSkew) || requestTimestamp > now.Add(maxSkew))
                return CallbackSignatureValidationResult.Reject(StatusCodes.Status401Unauthorized, "Callback timestamp is outside the accepted window.");

            if (nonce.Length > 128 || nonce.Any(char.IsControl))
                return CallbackSignatureValidationResult.Reject(StatusCodes.Status401Unauthorized, "Callback nonce is invalid.");

            var expectedSignature = ComputeSignature(request, body, timestamp, nonce);
            if (!FixedTimeEquals(NormalizeSignature(signature), expectedSignature))
                return CallbackSignatureValidationResult.Reject(StatusCodes.Status401Unauthorized, "Callback signature is invalid.");

            DateTimeOffset expiresAt;
            lock (_nonceGate)
            {
                RemoveExpiredNonces(now);
                if (_seenNonces.ContainsKey(nonce))
                {
                    _logger.LogWarning(
                        "Blocked replayed callback nonce for {Path}.",
                        PrivacyLogHelper.SanitizeForLog(request.Path.Value));
                    return CallbackSignatureValidationResult.Reject(StatusCodes.Status409Conflict, "Callback nonce was already used.");
                }

                var maxTrackedNonces = Math.Clamp(_options.MaxTrackedNonces, 100, 1_000_000);
                if (_seenNonces.Count >= maxTrackedNonces)
                {
                    _logger.LogError(
                        "Callback nonce capacity reached. Rejecting signed callback for {Path}.",
                        PrivacyLogHelper.SanitizeForLog(request.Path.Value));
                    return CallbackSignatureValidationResult.Reject(
                        StatusCodes.Status503ServiceUnavailable,
                        "Callback replay protection is temporarily unavailable.");
                }

                expiresAt = now.AddSeconds(Math.Clamp(_options.NonceTtlSeconds, 60, 3600));
                _seenNonces.Add(nonce, expiresAt);
                _nonceExpirations.Add((expiresAt, nonce));
            }

            // A chave primária do evento mantém o recibo mesmo após reiniciar o processo.
            var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_options.SharedKey),
                Encoding.UTF8.GetBytes("monitor-receipt:v1:" + nonce));
            return CallbackSignatureValidationResult.Allow(() => ReleaseReservation(nonce, expiresAt),
                new Guid(digest.AsSpan(0, 16)));
        }

        private void ReleaseReservation(string nonce, DateTimeOffset expiresAt)
        {
            lock (_nonceGate)
            {
                if (_seenNonces.TryGetValue(nonce, out var current) && current == expiresAt)
                {
                    _seenNonces.Remove(nonce);
                    _nonceExpirations.Remove((expiresAt, nonce));
                }
            }
        }

        public string ComputeSignature(HttpRequest request, string body, string timestamp, string nonce)
        {
            return ComputeSignature(request, Encoding.UTF8.GetBytes(body ?? string.Empty), timestamp, nonce);
        }

        public string ComputeSignature(HttpRequest request, ReadOnlySpan<byte> body, string timestamp, string nonce)
        {
            return CallbackSignatureCanonicalizer.ComputeSignature(
                _options.SharedKey,
                request.Method,
                request.Path.Value ?? string.Empty,
                request.QueryString.HasValue ? request.QueryString.Value! : string.Empty,
                timestamp,
                nonce,
                body);
        }

        private static string GetHeaderName(string configuredHeaderName, string fallback)
        {
            return string.IsNullOrWhiteSpace(configuredHeaderName) ? fallback : configuredHeaderName.Trim();
        }

        private static string NormalizeSignature(string signature)
        {
            var normalized = signature.Trim();
            return normalized.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase)
                ? normalized["sha256=".Length..].Trim()
                : normalized;
        }

        private static bool TryParseTimestamp(string timestamp, out DateTimeOffset parsed)
        {
            if (long.TryParse(timestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds))
            {
                try
                {
                    parsed = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
                    return true;
                }
                catch (ArgumentOutOfRangeException)
                {
                    parsed = default;
                    return false;
                }
            }

            return DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed);
        }

        private static bool FixedTimeEquals(string providedSignature, string expectedSignature)
        {
            try
            {
                var providedBytes = Convert.FromBase64String(providedSignature);
                var expectedBytes = Convert.FromBase64String(expectedSignature);

                return providedBytes.Length == expectedBytes.Length &&
                       CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private void RemoveExpiredNonces(DateTimeOffset now)
        {
            while (_nonceExpirations.Count > 0)
            {
                var entry = _nonceExpirations.Min;
                if (entry.ExpiresAt > now)
                    break;

                _nonceExpirations.Remove(entry);
                // Remova somente a reserva correspondente, nunca uma substituta com outro vencimento.
                ((ICollection<KeyValuePair<string, DateTimeOffset>>)_seenNonces)
                    .Remove(new(entry.Nonce, entry.ExpiresAt));
            }
        }
    }

    public sealed class CallbackSignatureValidationResult
    {
        private Action? _releaseReservation;

        private CallbackSignatureValidationResult(bool isAllowed, int statusCode, string message, Action? releaseReservation = null)
        {
            IsAllowed = isAllowed;
            StatusCode = statusCode;
            Message = message;
            _releaseReservation = releaseReservation;
        }

        public bool IsAllowed { get; }
        public int StatusCode { get; }
        public string Message { get; }

        // Uma nova tentativa pode reservar o mesmo nonce no mesmo instante.
        internal void ReleaseAfterFailedPersistence() => Interlocked.Exchange(ref _releaseReservation, null)?.Invoke();

        internal Guid? ReceiptId { get; private init; }

        public static CallbackSignatureValidationResult Allow(Action? releaseReservation = null, Guid? receiptId = null)
        {
            return new CallbackSignatureValidationResult(true, StatusCodes.Status200OK, string.Empty, releaseReservation)
            {
                ReceiptId = receiptId
            };
        }

        public static CallbackSignatureValidationResult Reject(int statusCode, string message)
        {
            return new CallbackSignatureValidationResult(false, statusCode, message);
        }
    }
}
