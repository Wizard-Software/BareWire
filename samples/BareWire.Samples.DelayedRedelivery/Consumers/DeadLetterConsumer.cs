using BareWire.Abstractions;
using BareWire.Samples.DelayedRedelivery.Messages;
using BareWire.Samples.DelayedRedelivery.Services;

namespace BareWire.Samples.DelayedRedelivery.Consumers;

/// <summary>
/// Receives shipments that exhausted every delayed redelivery level and were dead-lettered by the broker
/// into <c>shipments-dlq</c>. Marks the shipment dead-lettered; a real system would alert or park it.
/// </summary>
internal sealed partial class DeadLetterConsumer(
    ShipmentJournal journal,
    ILogger<DeadLetterConsumer> logger) : IConsumer<ShipShipment>
{
    /// <inheritdoc />
    public Task ConsumeAsync(ConsumeContext<ShipShipment> context)
    {
        string shipmentId = context.Message.ShipmentId;

        if (!ShipmentJournal.IsValidShipmentId(shipmentId))
        {
            LogUnknownShipment(context.MessageId);
            return Task.CompletedTask;
        }

        int? attempts = journal.MarkDeadLettered(shipmentId);
        if (attempts is null)
        {
            LogUnknownShipment(context.MessageId);
            return Task.CompletedTask;
        }

        LogDeadLettered(shipmentId, attempts.Value, context.MessageId);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Shipment {ShipmentId} dead-lettered after {Attempts} attempts - redelivery levels exhausted (message {MessageId})")]
    private partial void LogDeadLettered(string shipmentId, int attempts, Guid messageId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Message {MessageId} carries a missing, invalid or untracked shipment id; dead letter not recorded")]
    private partial void LogUnknownShipment(Guid messageId);
}
