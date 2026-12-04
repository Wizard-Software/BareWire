using System.Collections.Concurrent;

namespace BareWire.Outbox.EntityFramework.Internal;

// Tracks, per endpoint name, whether the "message without a valid MessageId skips the inbox" warning was logged.
internal sealed class EmptyMessageIdWarningGate
{
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);

    // True exactly once per endpoint name (first caller wins), false afterwards. Fast path: ContainsKey before TryAdd.
    internal bool TryEnterFirstWarning(string endpointName)
    {
        ArgumentNullException.ThrowIfNull(endpointName);

        if (_warned.ContainsKey(endpointName))
        {
            return false;
        }

        return _warned.TryAdd(endpointName, 0);
    }
}
