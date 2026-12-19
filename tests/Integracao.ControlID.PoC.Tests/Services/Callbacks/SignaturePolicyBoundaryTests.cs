using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Callbacks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.Callbacks;

public class SignaturePolicyBoundaryTests
{
    private const string Signature = "X-ControlID-Signature";
    private const string Timestamp = "X-ControlID-Timestamp";
    private const string Nonce = "X-ControlID-Nonce";
    private readonly TestClock _clock = new();

    [Fact]
    public void Validate_MissingSigningKeyFailsClosedBeforeReadingHeaders()
    {
        var validator = CreateValidator(" ");

        var result = validator.Validate(new DefaultHttpContext().Request, "");

        Assert.False(result.IsAllowed);
        Assert.Equal(StatusCodes.Status500InternalServerError, result.StatusCode);
        Assert.Null(result.ReceiptId);
    }

    [Theory]
    [InlineData("not-a-date", "Callback timestamp is invalid.")]
    [InlineData("9223372036854775807", "Callback timestamp is invalid.")]
    [InlineData("-31", "Callback timestamp is outside the accepted window.")]
    [InlineData("31", "Callback timestamp is outside the accepted window.")]
    public void Validate_RejectsInvalidOrOutOfWindowSignedTimestamp(string timestamp, string message)
    {
        var validator = CreateValidator();
        var request = SignedRequest(validator, timestamp);

        AssertUnauthorized(validator.Validate(request, ""), message);
    }

    [Theory]
    [InlineData("-30")]
    [InlineData("30")]
    [InlineData("1970-01-01T01:00:00+01:00")]
    public void Validate_AcceptsInclusiveSkewAndOffsetDatesWithMaximumNonce(string timestamp)
    {
        var validator = CreateValidator();
        var request = SignedRequest(validator, timestamp, new string('n', 128));

        var result = validator.Validate(request, "");

        Assert.True(result.IsAllowed);
        Assert.NotNull(result.ReceiptId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Validate_RejectsSignedNonceWithControlCharacterOrExcessLength(bool control)
    {
        var validator = CreateValidator();
        var request = SignedRequest(validator, nonce: control ? "a\tb" : new string('n', 129));

        AssertUnauthorized(validator.Validate(request, ""), "Callback nonce is invalid.");
    }

    [Theory]
    [InlineData("!invalid!")]
    [InlineData("AA==")]
    public void Validate_MalformedOrShortSignatureDoesNotReserveNonce(string invalid)
    {
        var validator = CreateValidator();
        var request = SignedRequest(validator);
        var valid = request.Headers[Signature].ToString();
        request.Headers[Signature] = invalid;

        AssertUnauthorized(validator.Validate(request, ""), "Callback signature is invalid.");

        request.Headers[Signature] = $" ShA256= {valid} ";
        Assert.True(validator.Validate(request, "").IsAllowed);
    }

    [Fact]
    public void Validate_BlankHeaderConfigurationUsesDefaultNamesAndNullBodyMatchesEmpty()
    {
        var validator = CreateValidator();
        var request = new DefaultHttpContext().Request;
        request.Method = HttpMethods.Post;
        request.Headers[Timestamp] = "0";
        request.Headers[Nonce] = "fixture";
        request.Headers[Signature] = validator.ComputeSignature(request, (string)null!, "0", "fixture");

        Assert.True(validator.Validate(request, "").IsAllowed);
        Assert.Equal(StatusCodes.Status409Conflict, validator.Validate(request, (string)null!).StatusCode);
    }

    [Fact]
    public void Repeated_failure_notification_cannot_release_a_retry_in_the_same_clock_tick()
    {
        var validator = CreateValidator();
        var request = SignedRequest(validator);
        var first = validator.Validate(request, "");
        Assert.True(first.IsAllowed);
        first.ReleaseAfterFailedPersistence();
        var retry = validator.Validate(request, "");
        Assert.True(retry.IsAllowed);
        first.ReleaseAfterFailedPersistence();
        Assert.Equal(StatusCodes.Status409Conflict, validator.Validate(request, "").StatusCode);
        retry.ReleaseAfterFailedPersistence();
        Assert.True(validator.Validate(request, "").IsAllowed);
    }

    [Fact]
    public async Task Concurrent_requests_for_one_nonce_have_exactly_one_owner()
    {
        var validator = CreateValidator();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 16).Select(async _ =>
        {
            var request = SignedRequest(validator);
            await start.Task.ConfigureAwait(false);
            return validator.Validate(request, "");
        }).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(attempts);
        var owner = Assert.Single(results, result => result.IsAllowed);
        Assert.NotNull(owner.ReceiptId);
        Assert.All(results.Where(result => !result.IsAllowed), result =>
        {
            Assert.Equal(StatusCodes.Status409Conflict, result.StatusCode);
            Assert.Null(result.ReceiptId);
            result.ReleaseAfterFailedPersistence();
        });
        Assert.Equal(StatusCodes.Status409Conflict, validator.Validate(SignedRequest(validator), "").StatusCode);
        owner.ReleaseAfterFailedPersistence();
        Assert.True(validator.Validate(SignedRequest(validator), "").IsAllowed);
    }

    [Fact]
    public void Equal_deadlines_preserve_case_distinct_nonces_and_release_exactly_one_slot()
    {
        var validator = CreateValidator(maxTracked: 100);
        CallbackSignatureValidationResult Reserve(string nonce, string time = "0") =>
            validator.Validate(SignedRequest(validator, time, nonce), "");

        var first = Reserve("A");
        Assert.True(first.IsAllowed);
        Assert.True(Reserve("a").IsAllowed);
        for (var index = 0; index < 98; index++)
            Assert.True(Reserve($"fixture-{index}").IsAllowed);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Reserve("extra").StatusCode);

        first.ReleaseAfterFailedPersistence();
        Assert.True(Reserve("extra").IsAllowed);
        first.ReleaseAfterFailedPersistence();
        Assert.Equal(StatusCodes.Status409Conflict, Reserve("a").StatusCode);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Reserve("A").StatusCode);

        _clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(60);
        Assert.True(Reserve("a", "60").IsAllowed);
        Assert.True(Reserve("extra", "60").IsAllowed);
        for (var index = 0; index < 98; index++)
            Assert.True(Reserve($"fixture-{index}", "60").IsAllowed);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Reserve("overflow", "60").StatusCode);
    }

    [Fact]
    public void Expiry_preserves_newer_reservations_and_replacements()
    {
        var validator = CreateValidator();
        var original = validator.Validate(SignedRequest(validator), "");
        Assert.True(original.IsAllowed);
        _clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(30);
        Assert.True(validator.Validate(SignedRequest(validator, "30", "other"), "").IsAllowed);

        _clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(60);
        var replacement = validator.Validate(SignedRequest(validator, "60"), "");
        Assert.True(replacement.IsAllowed);
        Assert.Equal(original.ReceiptId, replacement.ReceiptId);
        Assert.Equal(StatusCodes.Status409Conflict, validator.Validate(SignedRequest(validator, "60", "other"), "").StatusCode);

        _clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(90);
        Assert.True(validator.Validate(SignedRequest(validator, "90", "other"), "").IsAllowed);
        Assert.Equal(StatusCodes.Status409Conflict, validator.Validate(SignedRequest(validator, "90"), "").StatusCode);
    }

    [Fact]
    public void Late_failure_after_expiry_does_not_affect_other_reservations()
    {
        var validator = CreateValidator();
        var first = validator.Validate(SignedRequest(validator), "");
        Assert.True(first.IsAllowed);
        _clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(61);
        var other = SignedRequest(validator, "61", "other");
        Assert.True(validator.Validate(other, "").IsAllowed);
        first.ReleaseAfterFailedPersistence();
        Assert.Equal(StatusCodes.Status409Conflict, validator.Validate(other, "").StatusCode);
        Assert.True(validator.Validate(SignedRequest(validator, "61"), "").IsAllowed);
    }

    [Fact]
    public void ReleaseAfterFailedPersistence_ExpiredReservationCannotReleaseItsReplacement()
    {
        var validator = CreateValidator();
        var original = validator.Validate(SignedRequest(validator), "");
        Assert.True(original.IsAllowed);

        _clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(60);
        var request = SignedRequest(validator, "60");
        var replacement = validator.Validate(request, "");
        Assert.True(replacement.IsAllowed);
        Assert.NotNull(original.ReceiptId);
        Assert.Equal(original.ReceiptId, replacement.ReceiptId);

        original.ReleaseAfterFailedPersistence();
        var replay = validator.Validate(request, "");
        Assert.Equal(StatusCodes.Status409Conflict, replay.StatusCode);
        replay.ReleaseAfterFailedPersistence();
        Assert.Equal(StatusCodes.Status409Conflict, validator.Validate(request, "").StatusCode);
    }

    [Fact]
    public void NormalizeForDisplay_TruncatesOnlyAfterRemovingControls()
    {
        var limit = new string('x', 240);

        Assert.Equal(limit, SecurityTextHelper.NormalizeForDisplay("\0" + limit));
        Assert.Equal(new string('x', 237) + "...", SecurityTextHelper.NormalizeForDisplay(limit + "y"));
    }

    [Theory]
    [InlineData("\0\uFFFD", "fallback")]
    [InlineData("  a\u00C3\u00B1o\n", "a\u00F1o")]
    public void NormalizeForDisplay_HandlesEmptyAndLegacyEncodedText(string input, string expected)
    {
        Assert.Equal(expected, SecurityTextHelper.NormalizeForDisplay(input, "fallback"));
    }

    [Theory]
    [InlineData("\0", "****")]
    [InlineData("ab", "****")]
    [InlineData("abcde", "*****")]
    [InlineData("abcdef", "abc...ef")]
    public void MaskSensitiveValue_HidesOverlappingOrAdjacentEdges(string input, string expected)
    {
        Assert.Equal(expected, SecurityTextHelper.MaskSensitiveValue(input, prefix: 3, suffix: 2));
    }

    [Fact]
    public void BuildSafeUserMessage_TimeoutOmitsExceptionDetails()
    {
        var message = SecurityTextHelper.BuildSafeUserMessage("Callback", new TaskCanceledException("fixture-detail"));

        Assert.Equal("Callback: tempo de resposta excedido.", message);
    }

    private CallbackSignatureValidator CreateValidator(string key = "fixture", int maxTracked = 10_000)
    {
        var options = new CallbackSecurityOptions
        {
            RequireSignedRequests = true,
            SharedKey = key,
            SignatureHeaderName = " ",
            TimestampHeaderName = "",
            NonceHeaderName = " ",
            MaxClockSkewSeconds = 1,
            MaxTrackedNonces = maxTracked,
            NonceTtlSeconds = 60
        };
        return new CallbackSignatureValidator(
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<CallbackSignatureValidator>.Instance,
            _clock);
    }

    private static HttpRequest SignedRequest(CallbackSignatureValidator validator, string timestamp = "0", string nonce = "fixture")
    {
        var request = new DefaultHttpContext().Request;
        request.Method = HttpMethods.Post;
        request.Path = "/result";
        request.Headers[Timestamp] = timestamp;
        request.Headers[Nonce] = nonce;
        request.Headers[Signature] = validator.ComputeSignature(request, "", timestamp, nonce);
        return request;
    }

    private static void AssertUnauthorized(CallbackSignatureValidationResult result, string message)
    {
        Assert.False(result.IsAllowed);
        Assert.Equal(StatusCodes.Status401Unauthorized, result.StatusCode);
        Assert.Equal(message, result.Message);
        Assert.Null(result.ReceiptId);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
