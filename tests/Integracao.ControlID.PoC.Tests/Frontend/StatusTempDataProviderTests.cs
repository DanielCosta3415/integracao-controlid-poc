using System.Security.Cryptography;
using Integracao.ControlID.PoC.Services.Navigation;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class StatusTempDataProviderTests
{
    private sealed class StartedResponse : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private sealed class FaultingCookies(Exception error, bool cleanupFails = false) : ITempDataProvider
    {
        public List<int> Writes { get; } = [];
        public IDictionary<string, object?> LoadTempData(HttpContext context) => throw error;
        public void SaveTempData(HttpContext context, IDictionary<string, object?> values)
        {
            Writes.Add(values.Count);
            if (values.Count != 0 || cleanupFails)
                throw error;
        }
    }

    private readonly DefaultHttpContext _context = new();
    private readonly RecordingLog<StatusTempDataProvider> _log = new(LogLevel.Warning);
    private readonly Dictionary<string, object?> _notice = new()
    {
        ["StatusMessage"] = "private-feedback",
        ["StatusType"] = "warning"
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Failed_notice_expires_previous_cookie_once_and_logs_only_failure_type(bool cleanupFails)
    {
        var cookies = new FaultingCookies(new CryptographicException("private-error"), cleanupFails);
        new StatusTempDataProvider(cookies, _log).SaveTempData(_context, _notice);
        Assert.Equal(new[] { 2, 0 }, cookies.Writes);
        Assert.Equal(cleanupFails ? 2 : 1, _log.Messages.Count);
        Assert.Empty(_log.Exceptions);
        Assert.All(_log.Messages, message =>
        {
            Assert.Contains(nameof(CryptographicException), message);
            Assert.DoesNotContain("private", message);
        });
    }

    [Fact]
    public void No_second_write_after_headers()
    {
        _context.Features.Set<IHttpResponseFeature>(new StartedResponse());
        var cookies = new FaultingCookies(new InvalidOperationException(), true);
        new StatusTempDataProvider(cookies, _log).SaveTempData(_context, _notice);
        Assert.Single(cookies.Writes);
        Assert.Single(_log.Messages);
    }

    [Fact]
    public void Deletion_of_consumed_cookie_is_not_treated_as_a_new_notice()
    {
        _context.Request.Headers.Cookie = ".AspNetCore.Mvc.CookieTempDataProvider=fixture";
        var cookies = new FaultingCookies(new IOException(), true);
        var provider = new StatusTempDataProvider(cookies, _log);
        Assert.Throws<IOException>(() => provider.SaveTempData(_context, new Dictionary<string, object?>()));
        Assert.Equal(0, Assert.Single(cookies.Writes));
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void Non_feedback_values_and_unexpected_errors_are_not_silently_discarded()
    {
        var broken = new StatusTempDataProvider(new FaultingCookies(new FormatException()), _log);
        Assert.Throws<FormatException>(() => broken.SaveTempData(_context, _notice));
        var cookies = new FaultingCookies(new IOException());
        var provider = new StatusTempDataProvider(cookies, _log);
        Assert.Throws<IOException>(() => provider.LoadTempData(_context));
        Assert.Throws<IOException>(() => provider.LoadTempData(new DefaultHttpContext()));
        _notice["Other"] = "not-feedback";
        Assert.Throws<IOException>(() => provider.SaveTempData(_context, _notice));
        Assert.Single(cookies.Writes);
        Assert.Empty(_log.Messages);
    }
}
