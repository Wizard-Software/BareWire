namespace BareWire.DelayedRedelivery;

/// <summary>
/// Reads the untrusted delayed-redelivery counter header value into a bounded level count. Allocation-free
/// and never throws for any input value.
/// </summary>
internal static class DelayedRedeliveryCounter
{
    /// <summary>
    /// Reads <paramref name="value"/> as a count in <c>[0, maxValue]</c>. The grammar is strict: one or more
    /// ASCII digits and nothing else (no sign, no whitespace, no Unicode digits, no NUL); anything else,
    /// including an empty value, yields 0. A value above <paramref name="maxValue"/> (including values beyond
    /// the <see cref="int"/> range) saturates at <paramref name="maxValue"/>. The whole input is scanned, so
    /// a late non-digit still yields 0.
    /// </summary>
    /// <param name="value">The raw header value.</param>
    /// <param name="maxValue">The inclusive upper bound; must not be negative.</param>
    /// <returns>The clamped count.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxValue"/> is negative.</exception>
    internal static int Read(ReadOnlySpan<char> value, int maxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxValue);

        if (value.IsEmpty)
        {
            return 0;
        }

        // The accumulator never exceeds maxValue before a multiplication: once it does, a sticky flag is set
        // and accumulation stops, so it can never wrap around to a small value.
        long accumulator = 0;
        bool saturated = false;

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (!char.IsAsciiDigit(c))
            {
                return 0;
            }

            if (saturated)
            {
                continue;
            }

            accumulator = (accumulator * 10) + (c - '0');
            if (accumulator > maxValue)
            {
                saturated = true;
            }
        }

        return saturated ? maxValue : (int)accumulator;
    }

    /// <inheritdoc cref="Read(ReadOnlySpan{char}, int)" />
    internal static int Read(string? value, int maxValue) => Read(value.AsSpan(), maxValue);
}
