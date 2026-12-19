namespace Integracao.ControlID.PoC.Services.Observability;

public sealed class SensitiveDataProtectionVerificationState
{
    private readonly TimeProvider _clock;
    private long _verifiedAtUtcTicks;

    public SensitiveDataProtectionVerificationState() : this(TimeProvider.System)
    {
    }

    internal SensitiveDataProtectionVerificationState(TimeProvider clock) => _clock = clock;

    public bool IsFresh(TimeSpan maximumAge)
    {
        var verifiedAtUtcTicks = Interlocked.Read(ref _verifiedAtUtcTicks);
        if (verifiedAtUtcTicks == 0)
            return false;

        var elapsed = _clock.GetUtcNow() - new DateTimeOffset(verifiedAtUtcTicks, TimeSpan.Zero);
        return elapsed >= TimeSpan.Zero && elapsed <= maximumAge;
    }

    public void MarkVerified()
    {
        Interlocked.Exchange(ref _verifiedAtUtcTicks, _clock.GetUtcNow().UtcTicks);
    }

    public void Invalidate()
    {
        Interlocked.Exchange(ref _verifiedAtUtcTicks, 0);
    }
}
