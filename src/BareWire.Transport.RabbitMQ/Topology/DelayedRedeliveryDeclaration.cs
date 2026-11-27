namespace BareWire.Transport.RabbitMQ.Topology;

/// <summary>
/// Immutable record of one validated delayed-redelivery declaration for an endpoint queue.
/// </summary>
/// <param name="EndpointQueue">The endpoint queue that redelivered messages return to.</param>
/// <param name="Strategy">The broker mechanism.</param>
/// <param name="Intervals">The intervals in declaration order (defensive copy).</param>
/// <param name="LevelQueueNames">The level queue names in interval order; empty for the native strategy.</param>
/// <param name="MaxLength">The <c>x-max-length</c> applied to each level queue, if any.</param>
/// <param name="MaxLengthBytes">The <c>x-max-length-bytes</c> applied to each level queue, if any.</param>
internal sealed record DelayedRedeliveryDeclaration(
    string EndpointQueue,
    RabbitMqDelayedRedeliveryStrategy Strategy,
    IReadOnlyList<TimeSpan> Intervals,
    IReadOnlyList<string> LevelQueueNames,
    long? MaxLength,
    long? MaxLengthBytes);
