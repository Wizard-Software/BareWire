using System.Globalization;

namespace BareWire.Transport.InMemory.Internal;

/// <summary>
/// Formats and reads the delayed-redelivery counter header values the in-memory transport writes on a
/// redelivery copy. The values are small non-negative integers; the common range is served from string
/// literals so the cold redelivery path allocates no per-message number string.
/// </summary>
/// <remarks>
/// This type deliberately has no static fields: the transport assembly allows only a small set of
/// immutable static field types, and a literal <c>switch</c> keeps the same interned instance per value.
/// </remarks>
internal static class DelayedRedeliveryHeaderValues
{
    /// <summary>
    /// Formats <paramref name="value"/> as an invariant decimal string; values in the range 0 to 20 return an
    /// interned literal, larger values are formatted.
    /// </summary>
    /// <param name="value">The counter value. Must not be negative.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is negative.</exception>
    internal static string Format(int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);

        return value switch
        {
            0 => "0",
            1 => "1",
            2 => "2",
            3 => "3",
            4 => "4",
            5 => "5",
            6 => "6",
            7 => "7",
            8 => "8",
            9 => "9",
            10 => "10",
            11 => "11",
            12 => "12",
            13 => "13",
            14 => "14",
            15 => "15",
            16 => "16",
            17 => "17",
            18 => "18",
            19 => "19",
            20 => "20",
            _ => value.ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// Reads a transport-written counter value. A missing key yields 0. A value equal to one of the literals
    /// "0" to "20" is matched without parsing. Anything else follows a strict grammar: ASCII digits only —
    /// any other character (sign, whitespace, NUL, a non-ASCII digit) or an empty value yields 0; the digits
    /// are accumulated in a <see cref="long"/> and saturate at <see cref="int.MaxValue"/>, so a hostile value
    /// never wraps or throws.
    /// </summary>
    /// <param name="headers">The delivery's header entries.</param>
    /// <param name="name">The counter header name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="headers"/> or <paramref name="name"/> is <see langword="null"/>.</exception>
    internal static int ReadOrZero(IReadOnlyDictionary<string, string> headers, string name)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(name);

        if (!headers.TryGetValue(name, out string? value) || value is null)
        {
            return 0;
        }

        switch (value)
        {
            case "0": return 0;
            case "1": return 1;
            case "2": return 2;
            case "3": return 3;
            case "4": return 4;
            case "5": return 5;
            case "6": return 6;
            case "7": return 7;
            case "8": return 8;
            case "9": return 9;
            case "10": return 10;
            case "11": return 11;
            case "12": return 12;
            case "13": return 13;
            case "14": return 14;
            case "15": return 15;
            case "16": return 16;
            case "17": return 17;
            case "18": return 18;
            case "19": return 19;
            case "20": return 20;
        }

        if (value.Length == 0)
        {
            return 0;
        }

        long accumulated = 0;
        foreach (char c in value)
        {
            if (c is < '0' or > '9')
            {
                return 0;
            }

            // Saturate instead of wrapping: once above int.MaxValue the result is fixed, so stop growing.
            if (accumulated <= int.MaxValue)
            {
                accumulated = (accumulated * 10) + (c - '0');
            }
        }

        return accumulated > int.MaxValue ? int.MaxValue : (int)accumulated;
    }
}
