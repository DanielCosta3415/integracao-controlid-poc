using Microsoft.Extensions.Logging;

namespace Integracao.ControlID.PoC.Tests.TestSupport;

internal sealed class RecordingLog<T>(LogLevel level) : ILogger<T>
{
    internal List<string> Messages { get; } = [];
    internal List<EventId> Events { get; } = [];
    internal List<Exception> Exceptions { get; } = [];
    public bool IsEnabled(LogLevel logLevel) => logLevel == level;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public void Log<TState>(LogLevel logLevel, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
    {
        if (IsEnabled(logLevel))
        {
            Messages.Add(format(state, error));
            Events.Add(id);
            if (error != null)
                Exceptions.Add(error);
        }
    }
}
