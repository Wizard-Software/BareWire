using System.Runtime.CompilerServices;

namespace BareWire.Abstractions;

/// <summary>Validates the per-request timeout accepted by <see cref="IRequestClient{TRequest}"/>.</summary>
internal static class RequestTimeoutGuard
{
    // The longest delay a CancellationTokenSource timer accepts. It also fits the AMQP per-message expiration.
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    internal static void ThrowIfInvalid(
        TimeSpan timeout,
        [CallerArgumentExpression(nameof(timeout))] string? paramName = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero, paramName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, MaxTimeout, paramName);
    }
}
