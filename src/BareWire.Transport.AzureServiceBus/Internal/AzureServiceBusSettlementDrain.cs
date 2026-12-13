using Microsoft.Extensions.Logging;

namespace BareWire.Transport.AzureServiceBus.Internal;

/// <summary>
/// The bounded wait a stopping consumer performs before it releases its settlement path (registry entry,
/// receiver): a caller that is still processing a message it already received (for example a per-key ordering
/// lane that finishes after the stop) gets a short window to settle it, so the settlement does not hit a
/// consumer that is already gone and the message does not come back after its lock expires.
/// </summary>
/// <remarks>
/// Runs on the shutdown path and when an idle session is released; nothing here runs per message. Logs carry
/// identifiers and counts only — never message content, ordering keys, lock tokens or exception messages.
/// </remarks>
internal static partial class AzureServiceBusSettlementDrain
{
    /// <summary>
    /// How long a stopping consumer keeps its settlement path alive for a caller that does not report whether it is
    /// still working.
    /// </summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    /// <summary>The interval at which the pending count is re-checked. Shutdown path only.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);

    /// <summary>The coarser re-check interval used while an idle session waits, which can last minutes.</summary>
    internal static readonly TimeSpan IdlePollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Waits until <paramref name="pendingCount"/> reports no in-flight or in-progress settlement, the
    /// <paramref name="budget"/> is spent, or <paramref name="abortToken"/> is cancelled. The pending count is
    /// re-checked every <paramref name="pollInterval"/>. A spent budget does not end the wait while
    /// <paramref name="isCallerProcessing"/> reports that the caller still works on a message.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when every settlement finished; <see langword="false"/> when the budget ran out
    /// or the adapter is being disposed.
    /// </returns>
    internal static async Task<bool> WaitForSettlementsAsync(
        Func<int> pendingCount,
        Func<bool>? isCallerProcessing,
        TimeSpan budget,
        TimeProvider timeProvider,
        ILogger logger,
        string consumerId,
        string endpointName,
        TimeSpan pollInterval,
        CancellationToken abortToken)
    {
        ArgumentNullException.ThrowIfNull(pendingCount);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        // The adapter is being disposed: nothing is worth waiting for, its own shutdown releases everything.
        if (abortToken.IsCancellationRequested)
        {
            return false;
        }

        int pending = pendingCount();
        if (pending <= 0)
        {
            return true;
        }

        // A non-positive budget means "do not wait": release at once, as a consumer without this wait would.
        if (budget <= TimeSpan.Zero)
        {
            return false;
        }

        LogAwaitingSettlements(logger, consumerId, endpointName, pending);
        long start = timeProvider.GetTimestamp();
        try
        {
            while (true)
            {
                await Task.Delay(pollInterval, timeProvider, abortToken).ConfigureAwait(false);

                pending = pendingCount();
                if (pending <= 0)
                {
                    return true;
                }

                if (timeProvider.GetElapsedTime(start) >= budget && isCallerProcessing?.Invoke() != true)
                {
                    LogSettlementBudgetElapsed(logger, consumerId, endpointName, pending);
                    return false;
                }
            }
        }
        catch (OperationCanceledException) when (abortToken.IsCancellationRequested)
        {
            // The adapter started disposing while we waited: stop waiting, the shutdown sweep takes over.
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Consumer {ConsumerId} on queue '{QueueName}' waits for {Count} pending settlement(s) before release.")]
    private static partial void LogAwaitingSettlements(ILogger logger, string consumerId, string queueName, int count);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Consumer {ConsumerId} on queue '{QueueName}' released with {Count} pending settlement(s) after the settlement budget.")]
    private static partial void LogSettlementBudgetElapsed(ILogger logger, string consumerId, string queueName, int count);
}
