namespace BareWire.Abstractions.Exceptions;

/// <summary>
/// Thrown by <see cref="Transport.IDelayedRedeliveryTransport.RedeliverAsync"/> when the broker unambiguously
/// rejected the delayed copy (a negative publisher confirm, a returned unroutable message): the copy does not
/// exist, so the original message must not be acknowledged.
/// </summary>
/// <remarks>
/// Any other exception thrown by <c>RedeliverAsync</c> is an ambiguous outcome: the copy may or may not exist.
/// </remarks>
public sealed class DelayedRedeliveryRejectedException : BareWireException
{
    /// <summary>
    /// Gets the configured name of the endpoint whose redelivery was rejected.
    /// </summary>
    public string EndpointName { get; }

    /// <summary>
    /// Gets the one-based delayed redelivery level of the rejected copy.
    /// </summary>
    public int Level { get; }

    /// <summary>
    /// Gets the short, constant classification of the rejection (for example <c>nack</c>).
    /// </summary>
    public string Reason { get; }

    /// <summary>
    /// Initializes a new instance of <see cref="DelayedRedeliveryRejectedException"/>.
    /// </summary>
    /// <param name="endpointName">The configured endpoint name. Must not be null.</param>
    /// <param name="level">The one-based redelivery level. Must be at least 1.</param>
    /// <param name="reason">
    /// A short, constant classifier of the cause (for example <c>nack</c> or <c>returned: NO_ROUTE</c>); never a
    /// header value, message content, broker text or identifier, because it becomes part of <see cref="Exception.Message"/>.
    /// Must not be null.
    /// </param>
    /// <param name="innerException">The underlying exception, if any.</param>
    /// <exception cref="ArgumentNullException"><paramref name="endpointName"/> or <paramref name="reason"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is less than 1.</exception>
    public DelayedRedeliveryRejectedException(
        string endpointName,
        int level,
        string reason,
        Exception? innerException = null)
        : base(BuildMessage(endpointName, level, reason), innerException!)
    {
        EndpointName = endpointName;
        Level = level;
        Reason = reason;
    }

    private static string BuildMessage(string endpointName, int level, string reason)
    {
        ArgumentNullException.ThrowIfNull(endpointName);
        ArgumentNullException.ThrowIfNull(reason);
        ArgumentOutOfRangeException.ThrowIfLessThan(level, 1);

        return $"Delayed redelivery of a message on endpoint '{endpointName}' to level {level} was rejected " +
               $"({reason}); the delayed copy does not exist.";
    }
}
