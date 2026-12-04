using BareWire.Abstractions.Exceptions;

namespace BareWire.DelayedRedelivery;

/// <summary>
/// Immutable delayed redelivery (second-level retry) policy, built once at startup from an
/// <see cref="Abstractions.Configuration.IDelayedRedeliveryConfigurator"/> delegate. Decides whether a failure
/// is eligible for delayed redelivery, interprets the untrusted redelivery counter and selects the delay of
/// the next level. The hot-path members iterate private arrays only and make no allocations of the policy's
/// own.
/// </summary>
internal sealed class DelayedRedeliveryPolicy
{
    // The thrown exception is depth 0; depths 0..MaxUnwrapDepth are inspected for an excluded type.
    private const int MaxUnwrapDepth = 8;

    // Upper bound on the number of exceptions inspected per call, decremented once per visited exception.
    private const int MaxUnwrapNodes = 32;

    // Defensive copies: the only data the hot path iterates.
    private readonly TimeSpan[] _intervals;
    private readonly Type[] _handled;
    private readonly Type[] _ignored;

    internal DelayedRedeliveryPolicy(
        IReadOnlyList<TimeSpan> intervals,
        IReadOnlyList<Type> handledExceptions,
        IReadOnlyList<Type> ignoredExceptions,
        bool fullRetryEachCycle)
    {
        ArgumentNullException.ThrowIfNull(intervals);
        ArgumentNullException.ThrowIfNull(handledExceptions);
        ArgumentNullException.ThrowIfNull(ignoredExceptions);

        _intervals = Copy(intervals);
        _handled = Copy(handledExceptions);
        _ignored = Copy(ignoredExceptions);
        FullRetryEachCycle = fullRetryEachCycle;

        // Views are created once, here, and returned by reference afterwards; they are for startup
        // validation and tests only, never for the hot path.
        Intervals = Array.AsReadOnly(_intervals);
        HandledExceptions = Array.AsReadOnly(_handled);
        IgnoredExceptions = Array.AsReadOnly(_ignored);
    }

    /// <summary>Gets the number of delayed redelivery levels (zero is allowed; startup validation rejects it).</summary>
    internal int LevelCount => _intervals.Length;

    /// <summary>Gets a read-only view of the per-level delays.</summary>
    internal IReadOnlyList<TimeSpan> Intervals { get; }

    /// <summary>Gets a read-only view of the handled exception types.</summary>
    internal IReadOnlyList<Type> HandledExceptions { get; }

    /// <summary>Gets a read-only view of the ignored exception types.</summary>
    internal IReadOnlyList<Type> IgnoredExceptions { get; }

    /// <summary>Gets a value indicating whether the full in-process retry sequence runs on every cycle.</summary>
    internal bool FullRetryEachCycle { get; }

    /// <summary>
    /// Decides whether a failure is eligible for delayed redelivery. Order of evaluation: (1) built-in
    /// exclusion — the thrown exception, or any exception reachable through <see cref="Exception.InnerException"/>
    /// / <see cref="AggregateException.InnerExceptions"/> within the depth and node limits, is a
    /// <see cref="BareWireSerializationException"/> or <see cref="UnknownPayloadException"/> (matched by type,
    /// wherever it was thrown) — never eligible, and no <c>Handle</c> can opt it back in; (2) an
    /// <c>Ignore</c> match on the thrown exception only — not eligible; (3) an empty <c>Handle</c> list —
    /// eligible; (4) a <c>Handle</c> match on the thrown exception only — eligible; otherwise not eligible.
    /// Beyond the depth or node limit the walk stops and the exception counts as not excluded.
    /// <see cref="OperationCanceledException"/> gets no special treatment: whether a cancellation reaches the
    /// policy at all is the caller's decision.
    /// </summary>
    /// <param name="exception">The failure; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the message may be redelivered later.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    internal bool ShouldRedeliver(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        int budget = MaxUnwrapNodes;
        if (ContainsExcludedType(exception, 0, ref budget))
        {
            return false;
        }

        for (int i = 0; i < _ignored.Length; i++)
        {
            if (_ignored[i].IsInstanceOfType(exception))
            {
                return false;
            }
        }

        if (_handled.Length == 0)
        {
            return true;
        }

        for (int i = 0; i < _handled.Length; i++)
        {
            if (_handled[i].IsInstanceOfType(exception))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reads the redelivery counter header value, clamped to <c>[0, LevelCount]</c>. Never throws.</summary>
    /// <param name="headerValue">The raw, untrusted header value.</param>
    /// <returns>The clamped count.</returns>
    internal int ReadCount(ReadOnlySpan<char> headerValue) => DelayedRedeliveryCounter.Read(headerValue, LevelCount);

    /// <inheritdoc cref="ReadCount(ReadOnlySpan{char})" />
    internal int ReadCount(string? headerValue) => DelayedRedeliveryCounter.Read(headerValue, LevelCount);

    /// <summary>
    /// Selects the next level for a message that has already been redelivered
    /// <paramref name="currentCount"/> times. The count is clamped to <c>[0, LevelCount]</c>; when it reaches
    /// <see cref="LevelCount"/> (or there are no levels) the message is dead-lettered. Never throws.
    /// </summary>
    /// <param name="currentCount">The number of delayed redeliveries performed so far; any value.</param>
    /// <param name="nextLevel">The 1-based level to use, or 0 when the message must be dead-lettered.</param>
    /// <param name="delay">The delay of that level, or <c>default</c> when dead-lettering.</param>
    /// <returns><see langword="true"/> when another delayed redelivery should be scheduled.</returns>
    internal bool TryGetNextLevel(int currentCount, out int nextLevel, out TimeSpan delay)
    {
        int clamped = currentCount < 0 ? 0 : currentCount;
        if (clamped >= _intervals.Length)
        {
            nextLevel = 0;
            delay = default;
            return false;
        }

        nextLevel = clamped + 1;
        delay = _intervals[clamped];
        return true;
    }

    private static bool ContainsExcludedType(Exception exception, int depth, ref int budget)
    {
        if (depth > MaxUnwrapDepth || budget <= 0)
        {
            return false;
        }

        budget--;

        if (exception is BareWireSerializationException or UnknownPayloadException)
        {
            return true;
        }

        if (exception is AggregateException aggregate)
        {
            // Expanded only through InnerExceptions: its InnerException is the same object as the first
            // entry and must not be visited twice.
            var inner = aggregate.InnerExceptions;
            for (int i = 0; i < inner.Count; i++)
            {
                if (ContainsExcludedType(inner[i], depth + 1, ref budget))
                {
                    return true;
                }
            }

            return false;
        }

        return exception.InnerException is { } next && ContainsExcludedType(next, depth + 1, ref budget);
    }

    private static T[] Copy<T>(IReadOnlyList<T> source)
    {
        T[] copy = new T[source.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            copy[i] = source[i];
        }

        return copy;
    }
}
