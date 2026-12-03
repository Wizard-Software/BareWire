using System.Globalization;
using BareWire.Abstractions;
using BareWire.Abstractions.Transport;
using BareWire.Samples.DelayedRedelivery.Messages;
using BareWire.Samples.DelayedRedelivery.Services;

namespace BareWire.Samples.DelayedRedelivery.Consumers;

/// <summary>
/// Dispatches a shipment through the simulated carrier API. While the carrier is down the
/// <see cref="CarrierUnavailableException"/> is rethrown, so it reaches the in-process retry first and
/// the delayed redelivery levels afterwards.
/// </summary>
internal sealed partial class ShipmentConsumer(
    CarrierGateway gateway,
    ShipmentJournal journal,
    ILogger<ShipmentConsumer> logger) : IConsumer<ShipShipment>
{
    /// <inheritdoc />
    public Task ConsumeAsync(ConsumeContext<ShipShipment> context)
    {
        string shipmentId = context.Message.ShipmentId;

        // Data from the queue is untrusted: validate the id before touching any dictionary and never log
        // the raw value.
        if (!ShipmentJournal.IsValidShipmentId(shipmentId))
        {
            LogUnknownShipment(context.MessageId);
            return Task.CompletedTask;
        }

        int redeliveryCount = ReadRedeliveryCount(context.Headers);

        try
        {
            gateway.Dispatch(shipmentId);
        }
        catch (CarrierUnavailableException)
        {
            ShipmentAttempt? failed = journal.RecordAttempt(shipmentId, redeliveryCount, succeeded: false);
            if (failed is null)
            {
                LogUnknownShipment(context.MessageId);
            }
            else
            {
                LogAttemptFailed(shipmentId, failed.Attempt, redeliveryCount, context.MessageId);
            }

            // Rethrow: the exception must reach the retry / delayed redelivery machinery.
            throw;
        }

        ShipmentAttempt? delivered = journal.RecordAttempt(shipmentId, redeliveryCount, succeeded: true);
        if (delivered is null)
        {
            LogUnknownShipment(context.MessageId);
            return Task.CompletedTask;
        }

        journal.MarkDelivered(shipmentId);
        LogDelivered(shipmentId, delivered.Attempt, redeliveryCount, delivered.ElapsedMs, context.MessageId);
        return Task.CompletedTask;
    }

    // The counter is written by the transport, but a value read from the wire is untrusted: it is used
    // here only for display, and a missing or unparsable value counts as level 0.
    private static int ReadRedeliveryCount(IReadOnlyDictionary<string, string> headers) =>
        headers.TryGetValue(DelayedRedeliveryHeaders.Count, out string? raw)
        && int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int count)
            ? Math.Max(count, 0)
            : 0;

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Shipment {ShipmentId} attempt {Attempt} (redelivery level {RedeliveryCount}) failed: carrier unavailable (message {MessageId})")]
    private partial void LogAttemptFailed(string shipmentId, int attempt, int redeliveryCount, Guid messageId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Shipment {ShipmentId} delivered on attempt {Attempt} (redelivery level {RedeliveryCount}) after {ElapsedMs} ms (message {MessageId})")]
    private partial void LogDelivered(string shipmentId, int attempt, int redeliveryCount, long elapsedMs, Guid messageId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Message {MessageId} carries a missing, invalid or untracked shipment id; attempt not recorded")]
    private partial void LogUnknownShipment(Guid messageId);
}
