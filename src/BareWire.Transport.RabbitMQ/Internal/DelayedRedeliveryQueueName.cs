using System.Globalization;

namespace BareWire.Transport.RabbitMQ.Internal;

/// <summary>
/// Formats the names of delayed-redelivery level queues: <c>{endpointQueue}.delayed-redelivery.{interval}</c>.
/// </summary>
internal static class DelayedRedeliveryQueueName
{
    /// <summary>Separator between the endpoint queue name and the formatted interval.</summary>
    internal const string Infix = ".delayed-redelivery.";

    /// <summary>Maximum length of a queue name accepted by the broker, in UTF-8 bytes.</summary>
    internal const int MaxQueueNameBytes = 255;

    private const long SecondsPerMinute = 60;
    private const long SecondsPerHour = 3_600;
    private const long SecondsPerDay = 86_400;

    /// <summary>
    /// Formats an interval using the largest unit (<c>d</c>, <c>h</c>, <c>m</c>, <c>s</c>) that divides
    /// the whole number of seconds without a remainder, for example <c>10m</c>, <c>90m</c>, <c>90s</c>, <c>1d</c>.
    /// </summary>
    /// <param name="interval">A positive interval of whole seconds; validated by the caller.</param>
    /// <returns>The interval segment of a level queue name.</returns>
    internal static string FormatInterval(TimeSpan interval)
    {
        long seconds = interval.Ticks / TimeSpan.TicksPerSecond;

        (long unitSeconds, string suffix) = seconds switch
        {
            _ when seconds % SecondsPerDay == 0 => (SecondsPerDay, "d"),
            _ when seconds % SecondsPerHour == 0 => (SecondsPerHour, "h"),
            _ when seconds % SecondsPerMinute == 0 => (SecondsPerMinute, "m"),
            _ => (1L, "s"),
        };

        return string.Create(CultureInfo.InvariantCulture, $"{seconds / unitSeconds}{suffix}");
    }

    /// <summary>Builds the level queue name for an endpoint queue and interval.</summary>
    /// <param name="endpointQueue">The endpoint queue name.</param>
    /// <param name="interval">A validated interval of whole seconds.</param>
    /// <returns>The level queue name.</returns>
    internal static string Format(string endpointQueue, TimeSpan interval) =>
        string.Concat(endpointQueue, Infix, FormatInterval(interval));
}
