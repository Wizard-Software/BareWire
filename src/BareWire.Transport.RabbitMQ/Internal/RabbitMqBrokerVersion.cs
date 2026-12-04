using System.Globalization;
using System.Text;

namespace BareWire.Transport.RabbitMQ.Internal;

/// <summary>
/// Reads the RabbitMQ broker version from the server properties of an open connection.
/// </summary>
/// <remarks>
/// The startup topology check uses it for the native delivery-time strategy, which needs RabbitMQ 4.4. Any other
/// strategy check that depends on the broker version reuses this reader and the connection-start check in the
/// transport adapter instead of reading the version a second way.
/// </remarks>
internal static class RabbitMqBrokerVersion
{
    private const string VersionKey = "version";

    // A real version is a few characters long; the limit keeps a hostile or broken value from being decoded at all.
    private const int MaxValueLength = 64;

    /// <summary>
    /// Reads <c>version</c> (a UTF-8 byte array or a string) and parses its leading <c>major.minor[.patch]</c>
    /// segment, so <c>4.4.0-rc.1</c> reads as 4.4.0.
    /// </summary>
    /// <param name="serverProperties">The server properties of the connection, or <see langword="null"/>.</param>
    /// <returns>The version, or <see langword="null"/> when it is absent or cannot be parsed.</returns>
    internal static Version? Read(IDictionary<string, object?>? serverProperties)
    {
        if (serverProperties is null || !serverProperties.TryGetValue(VersionKey, out object? raw))
        {
            return null;
        }

        string? text = raw switch
        {
            string s => s.Length <= MaxValueLength ? s : null,
            byte[] bytes => DecodeAscii(bytes),
            _ => null,
        };

        return text is null ? null : ParseLeadingSegment(text);
    }

    private static string? DecodeAscii(byte[] bytes)
    {
        if (bytes.Length > MaxValueLength)
        {
            return null;
        }

        foreach (byte value in bytes)
        {
            if (value >= 0x80)
            {
                return null;
            }
        }

        return Encoding.ASCII.GetString(bytes);
    }

    // The longest prefix made of digits and dots, split into two or three numeric parts.
    private static Version? ParseLeadingSegment(string text)
    {
        int end = 0;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == '.'))
        {
            end++;
        }

        string[] parts = text[..end].Split('.');
        if (parts.Length is < 2 or > 3)
        {
            return null;
        }

        Span<int> numbers = stackalloc int[3];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return null;
            }
        }

        return parts.Length == 2
            ? new Version(numbers[0], numbers[1])
            : new Version(numbers[0], numbers[1], numbers[2]);
    }
}
