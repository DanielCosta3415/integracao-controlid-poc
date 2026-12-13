using Integracao.ControlID.PoC.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Services.ControlIDApi;

public sealed class OfficialApiCircuitBreaker
{
    private readonly Dictionary<string, CircuitState> _states = new();
    private readonly object _gate = new();
    private readonly ControlIdCircuitBreakerOptions _options;
    private readonly TimeProvider _timeProvider;
    private long _generation;

    public OfficialApiCircuitBreaker(
        IOptions<ControlIdCircuitBreakerOptions> options,
        TimeProvider? timeProvider = null)
    {
        _options = options.Value;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool TryAcquire(string endpointId, string deviceTarget, out TimeSpan retryAfter, out Receipt? receipt)
    {
        retryAfter = TimeSpan.Zero;
        receipt = null;

        if (!_options.Enabled)
            return true;

        var key = BuildKey(endpointId, deviceTarget);
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            var state = GetOrCreateState(key, now);
            state.LastTouchedUtc = now;
            if (state.OpenUntilUtc is { } openUntil)
            {
                if (openUntil > now)
                {
                    retryAfter = openUntil - now;
                    return false;
                }

                state.Generation = ++_generation;
                state.HalfOpenProbeActive = true;
                state.OpenUntilUtc = now.Add(BreakDuration);
            }

            receipt = new Receipt(this, key, state.Generation);
            return true;
        }
    }

    private void Complete(string key, long generation, bool? success)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue(key, out var state) || state.Generation != generation)
                return;

            var now = _timeProvider.GetUtcNow();
            state.LastTouchedUtc = now;
            if (success is null)
            {
                if (state.HalfOpenProbeActive)
                {
                    state.Generation = ++_generation;
                    state.OpenUntilUtc = now;
                    state.HalfOpenProbeActive = false;
                }

                return;
            }

            if (success.Value)
            {
                state.ConsecutiveFailures = 0;
                state.OpenUntilUtc = null;
                state.HalfOpenProbeActive = false;
            }
            else if (++state.ConsecutiveFailures >= FailureThreshold || state.HalfOpenProbeActive)
            {
                state.Generation = ++_generation;
                state.OpenUntilUtc = now.Add(BreakDuration);
                state.HalfOpenProbeActive = false;
            }
        }
    }

    public sealed class Receipt : IDisposable
    {
        private OfficialApiCircuitBreaker? _owner;
        private readonly string _key;
        private readonly long _generation;

        internal Receipt(OfficialApiCircuitBreaker owner, string key, long generation)
        {
            _owner = owner;
            _key = key;
            _generation = generation;
        }

        public void RecordSuccess() => Complete(true);

        public void RecordFailure() => Complete(false);

        public void Dispose() => Complete(null);

        private void Complete(bool? success) =>
            Interlocked.Exchange(ref _owner, null)?.Complete(_key, _generation, success);
    }

    public static bool IsTransientStatusCode(int statusCode)
    {
        return statusCode == StatusCodes.Status408RequestTimeout ||
               statusCode == StatusCodes.Status429TooManyRequests ||
               statusCode >= StatusCodes.Status500InternalServerError;
    }

    private int FailureThreshold => Math.Clamp(_options.FailureThreshold, 1, 100);

    private TimeSpan BreakDuration => TimeSpan.FromSeconds(Math.Clamp(_options.BreakDurationSeconds, 1, 3600));

    private int MaxTrackedStates => Math.Clamp(_options.MaxTrackedStates, 16, 4096);

    private TimeSpan StateRetention => TimeSpan.FromSeconds(Math.Max(
        Math.Clamp(_options.StateRetentionSeconds, 60, 86_400),
        BreakDuration.TotalSeconds));

    // Called under _gate so eviction and generation validation are atomic.
    private CircuitState GetOrCreateState(string key, DateTimeOffset now)
    {
        if (_states.TryGetValue(key, out var existing))
            return existing;

        foreach (var candidate in _states)
        {
            if (now - candidate.Value.LastTouchedUtc > StateRetention)
                _states.Remove(candidate.Key);
        }

        if (_states.Count >= MaxTrackedStates)
        {
            var oldest = _states.MinBy(static candidate => candidate.Value.LastTouchedUtc);
            _states.Remove(oldest.Key);
        }

        var state = new CircuitState { LastTouchedUtc = now, Generation = ++_generation };
        _states.Add(key, state);
        return state;
    }

    private static string BuildKey(string endpointId, string deviceTarget)
    {
        return $"{deviceTarget.Trim().ToUpperInvariant()}::{endpointId.Trim().ToUpperInvariant()}";
    }

    private sealed class CircuitState
    {
        public long Generation { get; set; }

        public int ConsecutiveFailures { get; set; }

        public DateTimeOffset? OpenUntilUtc { get; set; }

        public bool HalfOpenProbeActive { get; set; }

        public DateTimeOffset LastTouchedUtc { get; set; }
    }
}
