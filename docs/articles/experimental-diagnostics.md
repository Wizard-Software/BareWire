# Experimental Diagnostics

Some BareWire APIs are marked with the .NET `[Experimental]` attribute. Using such an API reports a
diagnostic with a `BWEXP` identifier, and the compiler treats it as an error, so you opt in explicitly.
The diagnostic links to the matching section of this page.

To opt in, suppress the diagnostic where you use the API:

```csharp
#pragma warning disable BWEXP0043
```

or for the whole project:

```xml
<PropertyGroup>
  <NoWarn>$(NoWarn);BWEXP0043</NoWarn>
</PropertyGroup>
```

An API keeps the attribute until the behaviour behind it is covered by a test in CI.

<a id="BWEXP0043"></a>

## BWEXP0043

The RabbitMQ delayed redelivery strategy `RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime`.
Instead of one level queue per interval, the transport republishes the failed message to the endpoint
queue with the `x-opt-delivery-time` header, and the broker holds it until that time.

Requirements:

- RabbitMQ 4.4 or later on every node of the cluster.
- A quorum endpoint queue declared with the BareWire topology.
- Intervals of whole seconds; `MaxLength` and `MaxLengthBytes` are rejected with this strategy.
- Synchronised clocks (NTP) on application hosts and broker nodes, because the delivery time is an
  absolute time taken from the application clock.

```csharp
#pragma warning disable BWEXP0043
topology.DeclareDelayedRedelivery("orders", d => d
    .Strategy(RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime)
    .Intervals(TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)));
#pragma warning restore BWEXP0043
```

See [Delayed Redelivery](delayed-redelivery.md#transport-support) and
[RabbitMQ Transport](transport-rabbitmq.md#delayed-redelivery).
