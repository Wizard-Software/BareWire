using Microsoft.Extensions.Logging;

namespace BareWire;

// Microsoft.Extensions.Logging rethrows what a logging provider throws. A log entry is a side effect: losing one must
// not fail a publish that already entered the channel or end a background loop.
internal class NonThrowingLogger(ILogger inner) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel)
    {
        try
        {
            return inner.IsEnabled(logLevel);
        }
        catch (Exception)
        {
            // One failing provider makes the whole check throw. Answer "enabled": the entry still reaches the others.
            return true;
        }
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        try
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
        }
        catch (Exception)
        {
            // Deliberately dropped: the only place to report it is the logger that has just failed. The other providers
            // have already received the entry.
        }
    }
}

internal sealed class NonThrowingLogger<T>(ILogger<T> inner) : NonThrowingLogger(inner), ILogger<T>;
