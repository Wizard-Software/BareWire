using System.Diagnostics.CodeAnalysis;
using BareWire.Abstractions;

namespace BareWire.Transport.RabbitMQ.Topology;

/// <summary>Broker mechanism used to delay a redelivered message.</summary>
public enum RabbitMqDelayedRedeliveryStrategy
{
    /// <summary>
    /// One quorum level queue per interval with <c>x-message-ttl</c> and dead-lettering back to the endpoint
    /// queue (default).
    /// </summary>
    TtlDeadLetterCascade = 0,

    /// <summary>
    /// Republishes the copy to the source quorum queue with <c>x-opt-delivery-time</c> set to the current time plus
    /// the delay (RabbitMQ 4.4+). No level queues are declared. The maximum delay is not documented by the broker;
    /// see the package README for the measured value.
    /// </summary>
    [Experimental(ExperimentalDiagnostics.DelayedRedeliveryNativeDeliveryTime, UrlFormat = ExperimentalDiagnostics.UrlFormat)]
    NativeDeliveryTime = 1,
}
