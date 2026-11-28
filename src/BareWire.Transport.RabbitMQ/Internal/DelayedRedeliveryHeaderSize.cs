using System.Text;
using RabbitMQ.Client;

namespace BareWire.Transport.RabbitMQ.Internal;

/// <summary>
/// Estimates the size of the AMQP content header frame of a delayed copy, so a copy that cannot fit the negotiated
/// <c>frame_max</c> is refused before a channel is touched. The estimate never undercounts: unknown pieces are
/// counted generously, so the only error is a copy refused slightly early, never one that reaches the wire too big.
/// </summary>
internal static class DelayedRedeliveryHeaderSize
{
    // The frame_max the broker offers by default; used while no publish connection has been negotiated yet.
    internal const uint DefaultFrameMax = 131_072;

    // Frame header (type, channel, size) 7 + class 2 + weight 2 + body size 8 + property flags 4 (one spare word)
    // + delivery mode 1 + priority 1 + timestamp 8 + the headers table length prefix 4 + frame end 1.
    private const int FixedOverhead = 7 + 2 + 2 + 8 + 4 + 1 + 1 + 8 + 4 + 1;

    // Type tag 1 + one-byte key length 1, plus the value's own tag and length prefix counted per value.
    private const int EntryOverhead = 2;

    // Value tag 1 + four-byte length prefix 4.
    private const int StringValueOverhead = 5;

    /// <summary>
    /// Returns an upper estimate, in bytes, of the content header frame for <paramref name="props"/> and
    /// <paramref name="headers"/>.
    /// </summary>
    internal static long Estimate(BasicProperties props, IReadOnlyDictionary<string, object?> headers)
    {
        long size = FixedOverhead
            + ShortString(props.AppId)
            + ShortString(props.ClusterId)
            + ShortString(props.ContentEncoding)
            + ShortString(props.ContentType)
            + ShortString(props.CorrelationId)
            + ShortString(props.Expiration)
            + ShortString(props.MessageId)
            + ShortString(props.ReplyTo)
            + ShortString(props.Type)
            + ShortString(props.UserId);

        foreach (KeyValuePair<string, object?> entry in headers)
        {
            size += EntryOverhead + Encoding.UTF8.GetByteCount(entry.Key) + ValueSize(entry.Value);
        }

        return size;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the frame estimated for the copy exceeds <paramref name="frameMax"/>.
    /// A <paramref name="frameMax"/> of zero means the connection negotiated no limit.
    /// </summary>
    internal static bool ExceedsFrameMax(BasicProperties props, IReadOnlyDictionary<string, object?> headers, uint frameMax) =>
        frameMax != 0 && Estimate(props, headers) > frameMax;

    private static int ShortString(string? value) =>
        value is null ? 0 : 1 + Encoding.UTF8.GetByteCount(value);

    private static long ValueSize(object? value) =>
        value switch
        {
            null => 0,
            string s => StringValueOverhead + Encoding.UTF8.GetByteCount(s),
            byte[] bytes => StringValueOverhead + bytes.Length,
            bool or byte or sbyte => 2,
            short or ushort => 3,
            int or uint or float => 5,
            long or ulong or double => 9,
            _ => StringValueOverhead + Encoding.UTF8.GetByteCount(value.ToString() ?? string.Empty),
        };
}
