using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.Services.ControlIDApi;

public class OfficialApiCircuitBreakerTests
{
    [Fact]
    public void TryAcquire_OpensCircuitAfterConfiguredFailures()
    {
        var breaker = CreateBreaker(new ControlIdCircuitBreakerOptions
        {
            Enabled = true,
            FailureThreshold = 2,
            BreakDurationSeconds = 60
        });

        Acquire(breaker).RecordFailure();
        Acquire(breaker).RecordFailure();

        Assert.False(breaker.TryAcquire("login", "http://device", out var retryAfter, out _));
        Assert.True(retryAfter.TotalSeconds > 0);
    }

    [Fact]
    public void RecordSuccess_ClosesCircuitOnlyForCurrentProbe()
    {
        var clock = new ManualTimeProvider();
        var breaker = CreateProbeBreaker(clock);
        var staleClosedRequest = Acquire(breaker);
        Acquire(breaker).RecordFailure();
        clock.Advance(TimeSpan.FromSeconds(11));

        var currentProbe = Acquire(breaker);
        staleClosedRequest.RecordSuccess();
        Assert.False(breaker.TryAcquire("login", "http://device", out _, out _));
        currentProbe.RecordSuccess();
        Acquire(breaker).Dispose();
    }

    [Fact]
    public void TryAcquire_AllowsOnlyOneHalfOpenProbe()
    {
        var clock = new ManualTimeProvider();
        var breaker = new OfficialApiCircuitBreaker(
            Microsoft.Extensions.Options.Options.Create(new ControlIdCircuitBreakerOptions
            {
                Enabled = true,
                FailureThreshold = 1,
                BreakDurationSeconds = 10
            }),
            clock);

        Acquire(breaker).RecordFailure();
        clock.Advance(TimeSpan.FromSeconds(11));

        using var probe = Acquire(breaker);
        Assert.False(breaker.TryAcquire("login", "http://device", out var retryAfter, out _));
        Assert.True(retryAfter > TimeSpan.Zero);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExpiredProbeCompletion_DoesNotOverwriteNewerProbe(bool staleSuccess)
    {
        var clock = new ManualTimeProvider();
        var breaker = CreateProbeBreaker(clock);

        Acquire(breaker).RecordFailure();
        clock.Advance(TimeSpan.FromSeconds(11));
        var oldProbe = Acquire(breaker);

        clock.Advance(TimeSpan.FromSeconds(11));
        var currentProbe = Acquire(breaker);
        if (staleSuccess)
        {
            oldProbe.RecordSuccess();
            Assert.False(breaker.TryAcquire("login", "http://device", out _, out _));
            currentProbe.RecordFailure();
            Assert.False(breaker.TryAcquire("login", "http://device", out _, out _));
        }
        else
        {
            currentProbe.RecordSuccess();
            oldProbe.RecordFailure();
            Acquire(breaker).Dispose();
        }
    }

    [Fact]
    public void Dispose_ReleasesProbeWithoutRecordingFailure()
    {
        var clock = new ManualTimeProvider();
        var breaker = CreateProbeBreaker(clock);
        Acquire(breaker).RecordFailure();
        clock.Advance(TimeSpan.FromSeconds(11));

        var abandonedProbe = Acquire(breaker);
        abandonedProbe.Dispose();
        using var currentProbe = Acquire(breaker);
        abandonedProbe.RecordSuccess();
        Assert.False(breaker.TryAcquire("login", "http://device", out _, out _));
    }

    [Fact]
    public void NewStates_EvictOldestEntryWhenConfiguredLimitIsReached()
    {
        var breaker = CreateBreaker(new ControlIdCircuitBreakerOptions
        {
            Enabled = true,
            FailureThreshold = 1,
            BreakDurationSeconds = 60,
            MaxTrackedStates = 16
        });

        for (var index = 0; index < 20; index++)
            Acquire(breaker, $"http://device-{index}").RecordFailure();

        Acquire(breaker, "http://device-0").Dispose();
    }

    [Theory]
    [InlineData(StatusCodes.Status408RequestTimeout, true)]
    [InlineData(StatusCodes.Status429TooManyRequests, true)]
    [InlineData(StatusCodes.Status500InternalServerError, true)]
    [InlineData(StatusCodes.Status400BadRequest, false)]
    [InlineData(StatusCodes.Status401Unauthorized, false)]
    public void IsTransientStatusCode_ClassifiesOnlyTransientFailures(int statusCode, bool expected)
    {
        Assert.Equal(expected, OfficialApiCircuitBreaker.IsTransientStatusCode(statusCode));
    }

    [Theory]
    [InlineData(60, false)]
    [InlineData(61, true)]
    public void LateFailure_OnlyOpensCircuitWhileOriginalStateIsRetained(int seconds, bool allowed)
    {
        var clock = new ManualTimeProvider();
        var breaker = new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(
            new ControlIdCircuitBreakerOptions
            {
                Enabled = true,
                FailureThreshold = 1,
                BreakDurationSeconds = 10,
                StateRetentionSeconds = 60
            }), clock);

        using var delayed = Acquire(breaker);
        clock.Advance(TimeSpan.FromSeconds(seconds));
        // A new device triggers eviction before the original key is reused.
        Acquire(breaker, "http://other").RecordSuccess();
        Acquire(breaker).RecordSuccess();
        delayed.RecordFailure();

        var acquired = breaker.TryAcquire("login", "http://device", out var retry, out var receipt);
        receipt?.Dispose();
        Assert.Equal(allowed, acquired);
        Assert.Equal(allowed ? TimeSpan.Zero : TimeSpan.FromSeconds(10), retry);
    }

    [Fact]
    public void Failure_after_eviction_does_not_recreate_state_or_displace_an_open_circuit()
    {
        var clock = new ManualTimeProvider();
        var breaker = new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(
            new ControlIdCircuitBreakerOptions
            {
                Enabled = true,
                FailureThreshold = 1,
                MaxTrackedStates = 16,
                BreakDurationSeconds = 60
            }), clock);
        using var delayed = Acquire(breaker);
        for (var i = 0; i < 16; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            Acquire(breaker, $"http://device-{i}").RecordFailure();
        }

        delayed.RecordFailure();
        Assert.False(breaker.TryAcquire("login", "http://device-0", out var retry, out var receipt));
        Assert.Null(receipt);
        Assert.Equal(TimeSpan.FromSeconds(45), retry);
        Acquire(breaker).RecordSuccess();
    }

    private static OfficialApiCircuitBreaker CreateBreaker(ControlIdCircuitBreakerOptions options)
    {
        return new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(options));
    }

    private static OfficialApiCircuitBreaker CreateProbeBreaker(ManualTimeProvider clock) =>
        new(Microsoft.Extensions.Options.Options.Create(new ControlIdCircuitBreakerOptions
        {
            Enabled = true,
            FailureThreshold = 1,
            BreakDurationSeconds = 10
        }), clock);

    private static OfficialApiCircuitBreaker.Receipt Acquire(
        OfficialApiCircuitBreaker breaker, string device = "http://device")
    {
        Assert.True(breaker.TryAcquire("login", device, out _, out var receipt));
        return Assert.IsType<OfficialApiCircuitBreaker.Receipt>(receipt);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 8, 13, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration)
        {
            _utcNow = _utcNow.Add(duration);
        }
    }
}
