using Integracao.ControlID.PoC.Services.Push;
using Microsoft.AspNetCore.Http;

namespace Integracao.ControlID.PoC.Tests.Services.Push;

public class PushIdempotencyKeyResolverTests
{
    [Fact]
    public void Resolve_ReturnsSameGuidForSameHeaderKey()
    {
        var resolver = new PushIdempotencyKeyResolver();
        var first = new DefaultHttpContext();
        var second = new DefaultHttpContext();
        first.Request.Headers["Idempotency-Key"] = "same-operation";
        second.Request.Headers["Idempotency-Key"] = "same-operation";

        Assert.True(resolver.TryResolve(first.Request, "result", "device-1", out var firstId));
        Assert.True(resolver.TryResolve(second.Request, "result", "device-1", out var secondId));
        Assert.NotNull(firstId);
        Assert.Equal(firstId, secondId);
        Assert.True(resolver.TryResolve(second.Request, "result", "device-2", out var otherDevice));
        Assert.True(resolver.TryResolve(second.Request, "legacy_receive", "device-1", out var otherRoute));
        Assert.NotEqual(firstId, otherDevice);
        Assert.NotEqual(firstId, otherRoute);
    }

    [Fact]
    public void Resolve_NamespacesGuidAndRejectsConflictingSources()
    {
        var expected = Guid.NewGuid();
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?idempotency_key={expected}");
        context.Request.Headers["Idempotency-Key"] = "ignored-header";

        var resolver = new PushIdempotencyKeyResolver();
        Assert.False(resolver.TryResolve(context.Request, "result", "device-1", out _));
        context.Request.Headers.Remove("Idempotency-Key");
        Assert.True(resolver.TryResolve(context.Request, "result", "device-1", out var id));
        Assert.NotNull(id);
        Assert.NotEqual(expected, id);
        Assert.False(resolver.TryResolve(context.Request, "result", null, out _));
    }

    [Fact]
    public void Resolve_RejectsOversizedKeys()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["Idempotency-Key"] = new string('x', 129);

        Assert.False(new PushIdempotencyKeyResolver().TryResolve(context.Request, "result", "device-1", out _));
    }
}
