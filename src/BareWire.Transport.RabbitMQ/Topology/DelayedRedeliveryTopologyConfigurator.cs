namespace BareWire.Transport.RabbitMQ.Topology;

/// <summary>Collects the settings of <see cref="IDelayedRedeliveryTopologyConfigurator"/>.</summary>
internal sealed class DelayedRedeliveryTopologyConfigurator : IDelayedRedeliveryTopologyConfigurator
{
    private TimeSpan[] _intervals = [];
    private RabbitMqDelayedRedeliveryStrategy _strategy = RabbitMqDelayedRedeliveryStrategy.TtlDeadLetterCascade;
    private long? _maxLength;
    private long? _maxLengthBytes;

    /// <inheritdoc />
    public IDelayedRedeliveryTopologyConfigurator Intervals(params TimeSpan[] intervals)
    {
        ArgumentNullException.ThrowIfNull(intervals);
        _intervals = [.. intervals];
        return this;
    }

    /// <inheritdoc />
    public IDelayedRedeliveryTopologyConfigurator Strategy(RabbitMqDelayedRedeliveryStrategy strategy)
    {
        _strategy = strategy;
        return this;
    }

    /// <inheritdoc />
    public IDelayedRedeliveryTopologyConfigurator MaxLength(long messages)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(messages, 0L);
        _maxLength = messages;
        return this;
    }

    /// <inheritdoc />
    public IDelayedRedeliveryTopologyConfigurator MaxLengthBytes(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(bytes, 0L);
        _maxLengthBytes = bytes;
        return this;
    }

    /// <summary>Validates the collected settings and builds the declaration.</summary>
    /// <param name="endpointQueue">The endpoint queue name.</param>
    /// <returns>The validated declaration.</returns>
    internal DelayedRedeliveryDeclaration Build(string endpointQueue) =>
        DelayedRedeliveryTopology.CreateDeclaration(endpointQueue, _strategy, _intervals, _maxLength, _maxLengthBytes);
}
